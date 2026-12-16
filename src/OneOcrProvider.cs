using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace GameTranslator
{
    /// <summary>
    /// Native P/Invoke wrapper for Windows 11 Snipping Tool's local neural OCR engine (oneocr.dll + oneocr.onemodel).
    /// Auto-discovers oneocr.dll from:
    ///   1) &lt;rootDir&gt;\ocr\oneocr\ or &lt;exeDir&gt;\oneocr\
    ///   2) %USERPROFILE%\.config\oneocr\
    ///   3) Installed Windows 11 Snipping Tool package (Microsoft.ScreenSketch) via PackageRootFolder registry lookup.
    /// </summary>
    internal sealed class OneOcrProvider : IDisposable
    {
        private const string ModelKey = "kj)TGtrK>f]b[Piow.gU+nC@s\"\"\"\"\"\"4";
        private const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x00000008;

        [StructLayout(LayoutKind.Sequential)]
        private struct OneOcrImage
        {
            public int type;       // 3 = BGRA (Format32bppArgb in GDI+)
            public int width;
            public int height;
            public int reserved;
            public long step_size;
            public IntPtr data_ptr;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long CreateOcrInitOptionsFn(out long initOptions);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long OcrInitOptionsSetUseModelDelayLoadFn(long initOptions, byte value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long CreateOcrPipelineFn(IntPtr modelPathUtf8, IntPtr modelKeyUtf8, long initOptions, out long pipeline);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long CreateOcrProcessOptionsFn(out long processOptions);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long OcrProcessOptionsSetMaxRecognitionLineCountFn(long processOptions, long maxLines);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long RunOcrPipelineFn(long pipeline, ref OneOcrImage img, long processOptions, out long ocrResult);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long GetOcrLineCountFn(long ocrResult, out long lineCount);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long GetOcrLineFn(long ocrResult, long index, out long lineHandle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long GetOcrLineContentFn(long lineHandle, out IntPtr utf8Ptr);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ReleaseHandleFn(long handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string lpFileName, IntPtr hReservedNull, uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectoryW(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        private readonly object _lock = new object();
        private IntPtr _hMod = IntPtr.Zero;
        private long _initOptions;
        private long _pipeline;
        private long _processOptions;
        private bool _disposed;

        private CreateOcrInitOptionsFn _createInitOptions;
        private OcrInitOptionsSetUseModelDelayLoadFn _setDelayLoad;
        private CreateOcrPipelineFn _createPipeline;
        private CreateOcrProcessOptionsFn _createProcessOptions;
        private OcrProcessOptionsSetMaxRecognitionLineCountFn _setMaxLines;
        private RunOcrPipelineFn _runPipeline;
        private GetOcrLineCountFn _getLineCount;
        private GetOcrLineFn _getLine;
        private GetOcrLineContentFn _getLineContent;
        private ReleaseHandleFn _releaseResult;
        private ReleaseHandleFn _releaseInitOptions;
        private ReleaseHandleFn _releasePipeline;
        private ReleaseHandleFn _releaseProcessOptions;

        public string SourceDir { get; private set; }

        public static OneOcrProvider TryCreate(string rootDir, out string failReason)
        {
            failReason = "";
            var dirs = DiscoverCandidateDirs(rootDir);
            if (dirs.Count == 0)
            {
                failReason = "未找到 oneocr.dll 與 oneocr.onemodel（可安裝 Win11 剪取工具或放至 ~/.config/oneocr/）";
                return null;
            }

            var errors = new List<string>();
            foreach (var dir in dirs)
            {
                string err;
                var inst = TryLoadFromDir(dir, out err);
                if (inst != null) return inst;
                errors.Add(dir + ": " + err);
            }
            failReason = "OneOCR 載入失敗 (" + string.Join("; ", errors.ToArray()) + ")";
            return null;
        }

        private static List<string> DiscoverCandidateDirs(string rootDir)
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<string> tryAdd = delegate(string d)
            {
                if (string.IsNullOrEmpty(d)) return;
                try
                {
                    if (!Directory.Exists(d)) return;
                    string dll = Path.Combine(d, "oneocr.dll");
                    string mdl = Path.Combine(d, "oneocr.onemodel");
                    if (File.Exists(dll) && File.Exists(mdl) && seen.Add(d))
                        found.Add(d);
                }
                catch { }
            };

            if (!string.IsNullOrEmpty(rootDir))
            {
                tryAdd(Path.Combine(rootDir, "ocr", "oneocr"));
                tryAdd(Path.Combine(rootDir, "bin", "oneocr"));
            }
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!string.IsNullOrEmpty(exeDir))
            {
                tryAdd(Path.Combine(exeDir, "oneocr"));
                tryAdd(exeDir);
            }
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home))
                    tryAdd(Path.Combine(home, ".config", "oneocr"));
            }
            catch { }

            // Auto-discover installed Windows 11 Snipping Tool package (Microsoft.ScreenSketch)
            try
            {
                const string pkgKeyPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
                using (var key = Registry.CurrentUser.OpenSubKey(pkgKeyPath))
                {
                    if (key != null)
                    {
                        foreach (string subName in key.GetSubKeyNames())
                        {
                            if (!subName.StartsWith("Microsoft.ScreenSketch_", StringComparison.OrdinalIgnoreCase))
                                continue;
                            using (var sub = key.OpenSubKey(subName))
                            {
                                string pkgRoot = sub != null ? (sub.GetValue("PackageRootFolder") as string) : null;
                                if (!string.IsNullOrEmpty(pkgRoot))
                                {
                                    tryAdd(Path.Combine(pkgRoot, "SnippingTool"));
                                    tryAdd(pkgRoot);
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            return found;
        }

        private static T Bind<T>(IntPtr hMod, string name) where T : class
        {
            IntPtr p = GetProcAddress(hMod, name);
            if (p == IntPtr.Zero)
                throw new EntryPointNotFoundException("Missing OneOCR export: " + name);
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        private static string StageIfWindowsApps(string dir)
        {
            if (string.IsNullOrEmpty(dir) || dir.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) < 0)
                return dir;
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home)) return dir;
                string cacheDir = Path.Combine(home, ".config", "oneocr");
                Directory.CreateDirectory(cacheDir);
                string[] files = new string[] { "oneocr.dll", "oneocr.onemodel", "onnxruntime.dll" };
                foreach (string f in files)
                {
                    string src = Path.Combine(dir, f);
                    string dst = Path.Combine(cacheDir, f);
                    if (!File.Exists(src)) continue;
                    bool needCopy = !File.Exists(dst);
                    if (!needCopy)
                    {
                        var si = new FileInfo(src);
                        var di = new FileInfo(dst);
                        needCopy = (si.Length != di.Length);
                    }
                    if (needCopy) File.Copy(src, dst, true);
                }
                if (File.Exists(Path.Combine(cacheDir, "oneocr.dll")) && File.Exists(Path.Combine(cacheDir, "oneocr.onemodel")))
                    return cacheDir;
            }
            catch { }
            return dir;
        }

        private static OneOcrProvider TryLoadFromDir(string dir, out string error)
        {
            error = "";
            OneOcrProvider prov = null;
            try
            {
                dir = StageIfWindowsApps(dir);
                prov = new OneOcrProvider();
                prov.SourceDir = dir;

                string dllPath = Path.Combine(dir, "oneocr.dll");
                string modelPath = Path.Combine(dir, "oneocr.onemodel");

                try { SetDllDirectoryW(dir); } catch { }
                prov._hMod = LoadLibraryExW(dllPath, IntPtr.Zero, LOAD_WITH_ALTERED_SEARCH_PATH);
                if (prov._hMod == IntPtr.Zero)
                {
                    error = "LoadLibraryExW failed (Win32=" + Marshal.GetLastWin32Error() + ")";
                    prov.Dispose();
                    return null;
                }

                prov._createInitOptions = Bind<CreateOcrInitOptionsFn>(prov._hMod, "CreateOcrInitOptions");
                prov._setDelayLoad = Bind<OcrInitOptionsSetUseModelDelayLoadFn>(prov._hMod, "OcrInitOptionsSetUseModelDelayLoad");
                prov._createPipeline = Bind<CreateOcrPipelineFn>(prov._hMod, "CreateOcrPipeline");
                prov._createProcessOptions = Bind<CreateOcrProcessOptionsFn>(prov._hMod, "CreateOcrProcessOptions");
                prov._setMaxLines = Bind<OcrProcessOptionsSetMaxRecognitionLineCountFn>(prov._hMod, "OcrProcessOptionsSetMaxRecognitionLineCount");
                prov._runPipeline = Bind<RunOcrPipelineFn>(prov._hMod, "RunOcrPipeline");
                prov._getLineCount = Bind<GetOcrLineCountFn>(prov._hMod, "GetOcrLineCount");
                prov._getLine = Bind<GetOcrLineFn>(prov._hMod, "GetOcrLine");
                prov._getLineContent = Bind<GetOcrLineContentFn>(prov._hMod, "GetOcrLineContent");
                prov._releaseResult = Bind<ReleaseHandleFn>(prov._hMod, "ReleaseOcrResult");
                prov._releaseInitOptions = Bind<ReleaseHandleFn>(prov._hMod, "ReleaseOcrInitOptions");
                prov._releasePipeline = Bind<ReleaseHandleFn>(prov._hMod, "ReleaseOcrPipeline");
                prov._releaseProcessOptions = Bind<ReleaseHandleFn>(prov._hMod, "ReleaseOcrProcessOptions");

                if (prov._createInitOptions(out prov._initOptions) != 0)
                    throw new InvalidOperationException("CreateOcrInitOptions failed");
                if (prov._setDelayLoad(prov._initOptions, 0) != 0)
                    throw new InvalidOperationException("OcrInitOptionsSetUseModelDelayLoad failed");

                IntPtr modelPtr = AllocUtf8(modelPath);
                IntPtr keyPtr = AllocUtf8(ModelKey);
                try
                {
                    if (prov._createPipeline(modelPtr, keyPtr, prov._initOptions, out prov._pipeline) != 0)
                        throw new InvalidOperationException("CreateOcrPipeline failed");
                }
                finally
                {
                    Marshal.FreeHGlobal(modelPtr);
                    Marshal.FreeHGlobal(keyPtr);
                }

                if (prov._createProcessOptions(out prov._processOptions) != 0)
                    throw new InvalidOperationException("CreateOcrProcessOptions failed");
                if (prov._setMaxLines(prov._processOptions, 1000) != 0)
                    throw new InvalidOperationException("OcrProcessOptionsSetMaxRecognitionLineCount failed");

                return prov;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (prov != null) prov.Dispose();
                return null;
            }
            finally
            {
                try { SetDllDirectoryW(null); } catch { }
            }
        }

        private static IntPtr AllocUtf8(string s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            Marshal.WriteByte(ptr, bytes.Length, 0);
            return ptr;
        }

        private static string ReadUtf8(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return "";
            int len = 0;
            while (Marshal.ReadByte(ptr, len) != 0) len++;
            if (len == 0) return "";
            byte[] buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        public List<string> RecognizeLines(Bitmap bgraBmp)
        {
            var lines = new List<string>();
            if (bgraBmp == null || bgraBmp.Width < 50 || bgraBmp.Height < 50) return lines;

            lock (_lock)
            {
                if (_disposed || _pipeline == 0) return lines;

                var rect = new Rectangle(0, 0, bgraBmp.Width, bgraBmp.Height);
                BitmapData data = bgraBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                long ocrResult = 0;
                try
                {
                    var img = new OneOcrImage
                    {
                        type = 3,
                        width = bgraBmp.Width,
                        height = bgraBmp.Height,
                        reserved = 0,
                        step_size = data.Stride,
                        data_ptr = data.Scan0
                    };

                    if (_runPipeline(_pipeline, ref img, _processOptions, out ocrResult) != 0 || ocrResult == 0)
                        return lines;

                    long count;
                    if (_getLineCount(ocrResult, out count) != 0 || count <= 0)
                        return lines;

                    for (long i = 0; i < count; i++)
                    {
                        long lineHandle;
                        if (_getLine(ocrResult, i, out lineHandle) != 0 || lineHandle == 0) continue;
                        IntPtr contentPtr;
                        if (_getLineContent(lineHandle, out contentPtr) == 0 && contentPtr != IntPtr.Zero)
                        {
                            string txt = ReadUtf8(contentPtr);
                            if (!string.IsNullOrWhiteSpace(txt))
                                lines.Add(txt);
                        }
                    }
                }
                finally
                {
                    if (ocrResult != 0 && _releaseResult != null)
                        try { _releaseResult(ocrResult); } catch { }
                    bgraBmp.UnlockBits(data);
                }
            }
            return lines;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                try { if (_processOptions != 0 && _releaseProcessOptions != null) _releaseProcessOptions(_processOptions); } catch { }
                try { if (_pipeline != 0 && _releasePipeline != null) _releasePipeline(_pipeline); } catch { }
                try { if (_initOptions != 0 && _releaseInitOptions != null) _releaseInitOptions(_initOptions); } catch { }
                _processOptions = 0;
                _pipeline = 0;
                _initOptions = 0;
                try { if (_hMod != IntPtr.Zero) FreeLibrary(_hMod); } catch { }
                _hMod = IntPtr.Zero;
            }
        }
    }
}
