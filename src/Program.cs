using System;
using System.IO;
using System.Threading;
using System.Windows;

namespace GameTranslator
{
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            Native.InitDpi();

            bool created;
            Mutex mutex;
            try
            {
                mutex = new Mutex(true, "Global\\GameTranslator_Singleton", out created);
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
            using (mutex)
            {
                if (!created) return;

                string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                string rootDir = Path.GetFullPath(Path.Combine(exeDir, ".."));
                string gameId = "blue_archive";
                string activeGameFile = Path.Combine(rootDir, "state", "active_game.txt");
                if (File.Exists(activeGameFile))
                {
                    try
                    {
                        string saved = File.ReadAllText(activeGameFile).Trim();
                        if (!string.IsNullOrEmpty(saved)) gameId = saved;
                    }
                    catch { }
                }

                for (int i = 0; i < args.Length; i++)
                {
                    if ((args[i] == "--game" || args[i] == "-g") && i + 1 < args.Length)
                        gameId = args[i + 1];
                    else if (args[i] == "--root" && i + 1 < args.Length)
                        rootDir = args[i + 1];
                }

                string gamesDir = Path.Combine(rootDir, "games");
                string profilePath = Path.Combine(gamesDir, gameId, "profile.json");
                var profile = JsonUtil.LoadFile<GameProfile>(profilePath) ?? new GameProfile { id = gameId, name = gameId };

                var store = new IpcStore(rootDir, profile.id, profile.name, profile.glossary_extends);
                store.Log(string.Format("GameTranslator started pid={0} game={1} root={2}", System.Diagnostics.Process.GetCurrentProcess().Id, profile.id, rootDir));

                var ocr = new OcrEngineService(profile.source_lang, rootDir);
                store.SetOcrInfo(ocr.ActiveBackend, ocr.IsFallback, ocr.FallbackReason);
                ocr.BackendChanged += delegate(string eng, bool fb, string reason) { store.SetOcrInfo(eng, fb, reason); };
                store.Log("OCR initialized lang=" + ocr.ActiveLanguage + " backend=" + ocr.ActiveBackend + (ocr.IsFallback ? " (fallback)" : ""));

                var watcher = new WatcherService(profile, ocr, store);

                var noteService = new NoteService(store);
                var gateway = new AgentGateway(store, noteService);
                gateway.Start();

                var app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                var win = new MainWindow(store, ocr, watcher, gamesDir, noteService);
                app.MainWindow = win;
                watcher.Start();
                app.Run(win);
                gateway.Dispose();
                noteService.Dispose();
                ocr.Dispose();
            }
        }
    }
}
