using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;

namespace GameTranslator
{
    public class SceneVisualState
    {
        public bool WindowAvailable;
        public IntPtr GameHwnd;
        public Rectangle ClientRect;
        public bool HasDialogue;
        public bool IsDocument;
        public bool IsMailDocument;
        public bool HasChoices;
        public bool WgcActive;
        public List<Rectangle> ChoiceRects;

        public SceneVisualState()
        {
            ChoiceRects = new List<Rectangle>();
        }
    }

    public class WatcherService
    {
        private GameProfile _profile;
        private IGameDetector _detector;
        private readonly OcrEngineService _ocr;
        private readonly IpcStore _store;
        private readonly WindowCaptureService _wgc;

        private Thread _thread;
        private volatile bool _running;
        private volatile bool _paused;
        private volatile bool _holdCapture;
        private volatile bool _forceRescan;

        private string _lastDlgSig = "";
        private string _pendingDlgSig = "";
        private long _pendingDlgSinceMs;
        private int _pendingDlgWhiteCount;
        private int _lastDlgWhiteCount;
        private string _lastEmittedDlgKey = "";
        private string _lastEmittedDlgSig = "";

        private string _lastChoiceSig = "";
        private string _pendingChoiceSig = "";
        private long _pendingChoiceSinceMs;
        private string _lastEmittedChoiceKey = "";
        private List<string> _lastEmittedChoices = new List<string>();
        private string _choiceCandidateKey = "";
        private List<string> _choiceCandidateChoices = new List<string>();
        private int _choiceCandidateTries;
        private List<string> _recentEmittedChoices = new List<string>();
        private long _recentEmittedChoiceMs;
        private int _noChoiceFrames;
        private int _noDlgFrames;
        private bool _dialogueVisible;
        private bool _isDocumentVisible;
        private bool _isMailDocumentVisible;
        private List<Rectangle> _lastChoiceRects = new List<Rectangle>();
        private List<Rectangle> _lastEmittedChoiceRects = new List<Rectangle>();

        public event Action<string> StatusChanged;
        public event Action<OcrEvent, bool> EventEmitted;
        public event Action ChoicesCleared;
        public event Action<SceneVisualState> SceneUpdated;
        public event Action<bool> DialoguePendingChanged;

        public bool IsPaused { get { return _paused; } }
        public bool IsHoldingCapture { get { return _holdCapture; } }
        public GameProfile Profile { get { return _profile; } }

        public WatcherService(GameProfile profile, OcrEngineService ocr, IpcStore store)
        {
            _profile = profile;
            _ocr = ocr;
            _store = store;
            _wgc = new WindowCaptureService(delegate(string m) { _store.Log(m); });
            _detector = DetectorFactory.Create(profile.detector);
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            _thread = new Thread(Loop);
            _thread.IsBackground = true;
            _thread.Name = "GameWatcher";
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            try { if (_thread != null) _thread.Join(1000); } catch { }
        }

        public void SetPaused(bool paused)
        {
            _paused = paused;
            if (!_holdCapture) UpdateStatus(paused ? "paused" : "monitoring");
        }

        public void SetHoldCapture(bool hold, bool resetDedupe = false)
        {
            if (hold)
            {
                _holdCapture = true;
                _pendingReset = true;
                UpdateStatus("selecting_log");
            }
            else
            {
                if (resetDedupe) _pendingReset = true;
                _holdCapture = false;
            }
        }

        private readonly object _configLock = new object();
        private volatile bool _pendingReset;

        private void ResetDedupeStateOnLoopThread()
        {
            _lastDlgSig = "";
            _pendingDlgSig = "";
            _lastEmittedDlgKey = "";
            _lastEmittedDlgSig = "";
            _lastChoiceSig = "";
            _pendingChoiceSig = "";
            _lastEmittedChoiceKey = "";
            _lastEmittedChoices = new List<string>();
            _choiceCandidateKey = "";
            _choiceCandidateTries = 0;
            _choiceCandidateChoices = new List<string>();
            _recentEmittedChoices = new List<string>();
            _lastEmittedChoiceRects = new List<Rectangle>();
            _isDocumentVisible = false;
            _isMailDocumentVisible = false;
        }

        public void RequestForceRescan()
        {
            _pendingReset = true;
            _forceRescan = true;
        }

        public void UpdateProfile(GameProfile profile)
        {
            var det = DetectorFactory.Create(profile.detector);
            lock (_configLock)
            {
                _profile = profile;
                _detector = det;
            }
            _ocr.Initialize(profile.source_lang);
            _store.SetGame(profile.id, profile.name, profile.glossary_extends);
            RequestForceRescan();
        }

        private void UpdateStatus(string s)
        {
            _store.SetStatus(s);
            var h = StatusChanged;
            if (h != null) h(s);
        }

        private void EmitSceneState(SceneVisualState state)
        {
            var h = SceneUpdated;
            if (h != null) h(state);
        }

        private void Loop()
        {
            var sw = Stopwatch.StartNew();
            string lastStatus = "";

            while (_running)
            {
                try
                {
                    _store.PollOutbox();

                    if (_holdCapture)
                    {
                        _wgc.Reset();
                        if (lastStatus != "selecting_log") { lastStatus = "selecting_log"; UpdateStatus("selecting_log"); }
                        EmitSceneState(new SceneVisualState { WindowAvailable = false });
                        Thread.Sleep(150);
                        continue;
                    }

                    GameProfile findProfile;
                    lock (_configLock) { findProfile = _profile; }
                    var target = Native.FindTargetWindow(findProfile.process_names, findProfile.window_title_contains);
                    if (target == null || target.IsMinimized || target.ClientRect.Width < 200 || target.ClientRect.Height < 150)
                    {
                        _wgc.Reset();
                        if (lastStatus != "waiting_window") { lastStatus = "waiting_window"; UpdateStatus("waiting_window"); }
                        EmitSceneState(new SceneVisualState { WindowAvailable = false });
                        Thread.Sleep(400);
                        continue;
                    }

                    string desiredStatus = _paused ? "paused" : "monitoring";
                    if (lastStatus != desiredStatus) { lastStatus = desiredStatus; UpdateStatus(desiredStatus); }

                    Bitmap frame = _wgc.CaptureClient(target.Hwnd, target.ClientRect);
                    bool usedWgc = (frame != null);
                    if (!usedWgc) frame = Native.CaptureRect(target.ClientRect);
                    using (frame)
                    {
                        if (frame != null)
                        {
                            long nowMs = sw.ElapsedMilliseconds;
                            if (_pendingReset)
                            {
                                _pendingReset = false;
                                ResetDedupeStateOnLoopThread();
                            }
                            bool forced = _forceRescan;
                            _forceRescan = false;

                            GameProfile curProfile;
                            IGameDetector curDetector;
                            lock (_configLock)
                            {
                                curProfile = _profile;
                                curDetector = _detector;
                            }
                            var snap = curDetector.Analyze(frame, curProfile);
                            ProcessDialogue(frame, snap, nowMs, forced);
                            ProcessChoices(frame, snap, nowMs, forced);

                            if (snap.HasDialogue)
                            {
                                _noDlgFrames = 0;
                                _dialogueVisible = true;
                                _isDocumentVisible = (snap.DialogueSignature != null && snap.DialogueSignature.StartsWith("doc:"));
                                _isMailDocumentVisible = (snap.DialogueSignature != null && snap.DialogueSignature.StartsWith("doc:mail_"));
                            }
                            else
                            {
                                _noDlgFrames++;
                                if (_noDlgFrames >= 3)
                                {
                                    _dialogueVisible = false;
                                    _isDocumentVisible = false;
                                    _isMailDocumentVisible = false;
                                }
                            }

                            if (snap.HasChoices && snap.ChoiceRects.Count > 0)
                            {
                                if (_lastChoiceRects.Count == 0 || !SameChoiceLayout(_lastChoiceRects, snap.ChoiceRects, frame.Height))
                                    _lastChoiceRects = new List<Rectangle>(snap.ChoiceRects);
                            }
                            else if (_noChoiceFrames >= Math.Max(3, (int)curProfile.Cfg("choice_clear_frames", 8)))
                                _lastChoiceRects = new List<Rectangle>();

                            EmitSceneState(new SceneVisualState
                            {
                                WindowAvailable = true,
                                GameHwnd = target.Hwnd,
                                ClientRect = target.ClientRect,
                                HasDialogue = _dialogueVisible,
                                IsDocument = _dialogueVisible && _isDocumentVisible,
                                IsMailDocument = _dialogueVisible && _isMailDocumentVisible,
                                HasChoices = _lastChoiceRects.Count > 0,
                                WgcActive = usedWgc,
                                ChoiceRects = new List<Rectangle>(_lastChoiceRects)
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    _store.Log("Watcher loop error: " + ex.Message);
                    Thread.Sleep(400);
                }

                int sleepMs;
                lock (_configLock) { sleepMs = _profile != null ? _profile.poll_ms : 150; }
                Thread.Sleep(Math.Max(50, sleepMs));
            }
            _wgc.Dispose();
        }

        private void ProcessDialogue(Bitmap frame, DetectionSnapshot snap, long nowMs, bool forced)
        {
            if (!snap.HasDialogue)
            {
                _pendingDlgSig = "";
                return;
            }

            if (forced)
            {
                RunDialogueOcr(frame, snap, true);
                return;
            }

            double jitterTol = _profile.Cfg("sig_jitter_tol", 0.0);
            bool sameAsLastSig = (snap.DialogueSignature == _lastDlgSig)
                || (jitterTol > 0 && !string.IsNullOrEmpty(_lastDlgSig)
                    && SignaturesEffectivelyEqual(_lastDlgSig, snap.DialogueSignature, jitterTol)
                    && snap.DialogueWhiteCount <= _lastDlgWhiteCount + Math.Max(18, (int)(_lastDlgWhiteCount * 0.035))
                    && snap.DialogueWhiteCount >= _lastDlgWhiteCount - Math.Max(30, (int)(_lastDlgWhiteCount * 0.06)));

            if (!sameAsLastSig)
            {
                bool sameAsPending = (snap.DialogueSignature == _pendingDlgSig)
                    || (jitterTol > 0 && !string.IsNullOrEmpty(_pendingDlgSig)
                        && SignaturesEffectivelyEqual(_pendingDlgSig, snap.DialogueSignature, jitterTol)
                        && snap.DialogueWhiteCount <= _pendingDlgWhiteCount + Math.Max(20, (int)(_pendingDlgWhiteCount * 0.04)));

                if (!sameAsPending)
                {
                    // Notify overlay immediately when dialogue body signature shifts noticeably so stale translation hides fast
                    if (!string.IsNullOrEmpty(_lastDlgSig) && BodySignatureChangedSignificantly(_lastDlgSig, snap.DialogueSignature))
                    {
                        var ph = DialoguePendingChanged;
                        if (ph != null) ph(true);
                    }
                    _pendingDlgSig = snap.DialogueSignature;
                    _pendingDlgWhiteCount = snap.DialogueWhiteCount;
                    _pendingDlgSinceMs = nowMs;
                }
                else if (nowMs - _pendingDlgSinceMs >= _profile.settle_ms)
                {
                    RunDialogueOcr(frame, snap, false);
                }
            }
        }

        private static bool SignaturesEffectivelyEqual(string prevSig, string curSig, double bodyMaxDiff)
        {
            if (prevSig == curSig) return true;
            if (string.IsNullOrEmpty(prevSig) || string.IsNullOrEmpty(curSig)) return false;
            int p1 = prevSig.IndexOf('|');
            int p2 = curSig.IndexOf('|');
            if (p1 < 0 || p2 < 0) return false;

            int c1 = prevSig.LastIndexOf(':', p1);
            int c2 = curSig.LastIndexOf(':', p2);
            if ((c1 >= 0) != (c2 >= 0)) return false;
            if (c1 >= 0 && prevSig.Substring(0, c1) != curSig.Substring(0, c2)) return false;

            string spk1 = prevSig.Substring(c1 >= 0 ? c1 + 1 : 0, p1 - (c1 >= 0 ? c1 + 1 : 0));
            string spk2 = curSig.Substring(c2 >= 0 ? c2 + 1 : 0, p2 - (c2 >= 0 ? c2 + 1 : 0));
            if ((spk1 == "N") != (spk2 == "N")) return false;
            if (spk1 != spk2)
            {
                if (spk1.Length != spk2.Length || spk1.Length == 0) return false;
                int sDiff = 0;
                for (int i = 0; i < spk1.Length; i++) if (spk1[i] != spk2[i]) sDiff++;
                if ((double)sDiff / spk1.Length > 0.25) return false;
            }

            string b1 = prevSig.Substring(p1 + 1);
            string b2 = curSig.Substring(p2 + 1);
            if (b1.Length != b2.Length || b1.Length == 0) return false;
            int bDiff = 0;
            for (int i = 0; i < b1.Length; i++) if (b1[i] != b2[i]) bDiff++;
            return ((double)bDiff / b1.Length) <= bodyMaxDiff;
        }

        private static bool BodySignatureChangedSignificantly(string prevSig, string curSig, double threshold = 0.08)
        {
            if (string.IsNullOrEmpty(prevSig) || string.IsNullOrEmpty(curSig)) return true;
            // Signature format is "[layout:]spkSig|dlgSig"; compare only dlgSig so speaker-only flicker doesn't hide overlay
            int p1 = prevSig.IndexOf('|');
            int p2 = curSig.IndexOf('|');
            if (p1 < 0 || p2 < 0) return true;
            // Compare full layout prefix before spkSig (handles nested prefixes like "doc:mail_sparrow:N|...")
            int c1 = prevSig.LastIndexOf(':', p1);
            int c2 = curSig.LastIndexOf(':', p2);
            if ((c1 >= 0) != (c2 >= 0)) return true;
            if (c1 >= 0 && prevSig.Substring(0, c1) != curSig.Substring(0, c2)) return true;
            string a = prevSig.Substring(p1 + 1);
            string b = curSig.Substring(p2 + 1);
            if (a.Length != b.Length || a.Length == 0) return true;
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) diff++;
            return ((double)diff / a.Length) >= threshold;
        }

        private void ApplyLegacyBinarizeIfNeeded(Bitmap frame, DetectionSnapshot snap)
        {
            if (_ocr.PrefersRawImage || snap == null || snap.BinarizeMasks == null || snap.BinarizeMasks.Count == 0)
                return;
            foreach (var e in snap.BinarizeMasks)
                FastBitmapUtil.WriteMask(frame, e.Key, e.Value);
            snap.BinarizeMasks.Clear();
        }

        private void RunDialogueOcr(Bitmap frame, DetectionSnapshot snap, bool forced)
        {
            ApplyLegacyBinarizeIfNeeded(frame, snap);
            _lastDlgSig = snap.DialogueSignature;
            _lastDlgWhiteCount = snap.DialogueWhiteCount;
            _pendingDlgSig = "";

            var client = new Rectangle(0, 0, frame.Width, frame.Height);
            // Detectors may override the ROIs per frame (games with several dialogue layouts)
            Rectangle spkRect = !snap.SpeakerRoi.IsEmpty ? Rectangle.Intersect(snap.SpeakerRoi, client) : _profile.rois.speaker.ToPixels(client);
            Rectangle dlgRect = !snap.DialogueRoi.IsEmpty ? Rectangle.Intersect(snap.DialogueRoi, client) : _profile.rois.dialogue.ToPixels(client);

            string speaker = "";
            string body = "";

            if (snap.SpeakerText != null)
            {
                speaker = snap.SpeakerText;
            }
            else if (spkRect.Width > 0 && spkRect.Height > 0)
            {
                using (var spkBmp = frame.Clone(spkRect, frame.PixelFormat))
                {
                    speaker = _ocr.RecognizeText(spkBmp, Math.Max(140, _profile.ocr_target_height / 2), " ");
                }
            }
            using (var dlgBmp = frame.Clone(dlgRect, frame.PixelFormat))
            {
                body = _ocr.RecognizeText(dlgBmp, _profile.ocr_target_height, "\n");
            }

            // Strip trailing UI prompt artifacts like "Space" if accidentally inside ROI
            body = StripUiArtifacts(body);
            speaker = StripUiArtifacts(speaker);

            bool isJa = _profile != null && !string.IsNullOrEmpty(_profile.source_lang)
                && _profile.source_lang.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
            if (isJa)
            {
                body = FilterNonJapaneseNoiseLines(body);
                if (!string.IsNullOrEmpty(speaker) && !LooksLikeJapaneseText(speaker, 1, 0.45))
                    speaker = "";
            }

            if (string.IsNullOrWhiteSpace(body)) return;
            if (isJa)
            {
                double minJpRatio = _profile.Cfg("dialogue_min_jp_ratio", 0.45);
                int minJpChars = Math.Max(1, (int)_profile.Cfg("dialogue_min_jp_chars", 2));
                if (!LooksLikeJapaneseText(body, minJpChars, minJpRatio)) return;
            }

            // Deduplicate on dialogue body so speaker-area scanline/cursor jitter never logs the same line twice.
            // Also guard against tiny background/film-grain jitter re-OCRing the same line with ellipsis/dakuten noise.
            string key = NormalizeKey(body);
            double simThresh = _profile.Cfg("text_dedupe_sim", 0.72);
            bool sameAsLast = (key == _lastEmittedDlgKey)
                || (!string.IsNullOrEmpty(_lastEmittedDlgKey)
                    && !BodySignatureChangedSignificantly(_lastEmittedDlgSig, snap.DialogueSignature, 0.02)
                    && NormalizeOcrJitterKey(body) == NormalizeOcrJitterKey(_lastEmittedDlgKey))
                || (!string.IsNullOrEmpty(_lastEmittedDlgKey)
                    && simThresh > 0
                    && IsSimilarDialogueText(_lastEmittedDlgKey, body, simThresh));
            if (!forced && sameAsLast)
            {
                var ph = DialoguePendingChanged;
                if (ph != null) ph(false);
                return;
            }
            _lastEmittedDlgKey = key;
            _lastEmittedDlgSig = snap.DialogueSignature;
            _recentEmittedChoices.Clear();

            bool skipTrans = _paused && !forced;
            var ev = _store.EmitEvent("dialogue", speaker, body, null, null, null, "", skipTrans, forced);
            var h = EventEmitted;
            if (h != null) h(ev, skipTrans);
        }

        private void ProcessChoices(Bitmap frame, DetectionSnapshot snap, long nowMs, bool forced)
        {
            int clearFrames = Math.Max(3, (int)_profile.Cfg("choice_clear_frames", 8));
            if (!snap.HasChoices || snap.ChoiceRects.Count == 0)
            {
                _pendingChoiceSig = "";
                _choiceCandidateKey = "";
                _choiceCandidateChoices.Clear();
                _choiceCandidateTries = 0;
                _noChoiceFrames++;
                if (_noChoiceFrames == clearFrames && !string.IsNullOrEmpty(_lastEmittedChoiceKey))
                {
                    _lastChoiceSig = "";
                    _lastEmittedChoiceKey = "";
                    _lastEmittedChoices.Clear();
                    _lastEmittedChoiceRects = new List<Rectangle>();
                    _store.ClearCurrentChoices();
                    var ch = ChoicesCleared;
                    if (ch != null) ch();
                }
                return;
            }

            _noChoiceFrames = 0;

            if (forced)
            {
                RunChoicesOcr(frame, snap, true, nowMs);
                return;
            }

            if (snap.ChoicesSignature != _lastChoiceSig)
            {
                if (snap.ChoicesSignature != _pendingChoiceSig)
                {
                    _pendingChoiceSig = snap.ChoicesSignature;
                    _pendingChoiceSinceMs = nowMs;
                }
                else if (nowMs - _pendingChoiceSinceMs >= Math.Max(100, _profile.settle_ms - 20))
                {
                    RunChoicesOcr(frame, snap, false, nowMs);
                }
            }
        }

        private void RunChoicesOcr(Bitmap frame, DetectionSnapshot snap, bool forced, long nowMs)
        {
            ApplyLegacyBinarizeIfNeeded(frame, snap);
            _lastChoiceSig = snap.ChoicesSignature;
            _pendingChoiceSig = "";

            // Same buttons still on screen as the last emitted set: never re-emit. Our own bilingual overlay draws
            // translations next to the buttons (and is capturable), which changes the OCR text/signature and used to
            // loop: emit -> overlay text appears -> OCR differs -> emit again -> overlay cleared -> OCR differs...
            if (!forced && _lastEmittedChoiceRects.Count > 0 && SameChoiceLayout(_lastEmittedChoiceRects, snap.ChoiceRects, frame.Height))
                return;

            var choices = new List<string>();
            var rejected = new List<string>();
            foreach (var r in snap.ChoiceRects)
            {
                Rectangle safe = Rectangle.Intersect(r, new Rectangle(0, 0, frame.Width, frame.Height));
                if (safe.Width < 20 || safe.Height < 10) continue;
                using (var cb = frame.Clone(safe, frame.PixelFormat))
                {
                    string txt = CleanChoiceText(StripUiArtifacts(_ocr.RecognizeText(cb, 160, " ")));
                    if (string.IsNullOrWhiteSpace(txt)) continue;
                    if (LooksLikeChoiceText(txt)) choices.Add(txt);
                    else rejected.Add(txt);
                }
            }

            if (choices.Count == 0)
            {
                if (rejected.Count > 0)
                {
                    string rk = NormalizeKey(string.Join("||", rejected.ToArray()));
                    if (rk != _choiceCandidateKey)
                    {
                        _choiceCandidateKey = rk;
                        _store.Log("Choices rejected (not text-like): " + string.Join(" / ", rejected.ToArray()));
                        SaveChoiceDebugFrame(frame, snap, "rejected");
                    }
                }
                return;
            }

            string key = NormalizeKey(string.Join("||", choices.ToArray()));
            double simThresh = _profile.Cfg("choice_dedupe_sim", _profile.Cfg("text_dedupe_sim", 0.72));

            // Fuzzy text deduplication against currently visible choices (guards against OCR jitter & subset flicker)
            if (!forced && (key == _lastEmittedChoiceKey
                || (_lastEmittedChoices.Count > 0 && IsSimilarChoiceSet(_lastEmittedChoices, choices, simThresh))))
            {
                if (choices.Count >= _lastEmittedChoices.Count)
                    _lastEmittedChoiceRects = new List<Rectangle>(snap.ChoiceRects);
                return;
            }

            // Recent-choice cooldown: if choices briefly dropped out (>choice_clear_frames) due to background/camera
            // flicker and immediately reappeared with the same/similar text, re-latch silently without spamming events.
            int cooldownMs = Math.Max(0, (int)_profile.Cfg("choice_dedupe_cooldown_ms", 8000));
            if (!forced && cooldownMs > 0 && _recentEmittedChoices.Count > 0
                && (nowMs - _recentEmittedChoiceMs) <= cooldownMs
                && IsSimilarChoiceSet(_recentEmittedChoices, choices, simThresh))
            {
                _lastEmittedChoiceKey = NormalizeKey(string.Join("||", _recentEmittedChoices.ToArray()));
                _lastEmittedChoices = new List<string>(_recentEmittedChoices);
                _lastEmittedChoiceRects = new List<Rectangle>(snap.ChoiceRects);
                _recentEmittedChoiceMs = nowMs;
                return;
            }

            // Choice buttons slide/fade in: OCR of a half-drawn frame gives garbage that changes every pass.
            // Only emit once two consecutive OCR passes agree (or after 3 tries, so jittery OCR still gets through).
            bool matchesCandidate = (key == _choiceCandidateKey)
                || (_choiceCandidateChoices.Count == choices.Count && IsSimilarChoiceSet(_choiceCandidateChoices, choices, simThresh));
            if (!forced && !matchesCandidate && _choiceCandidateTries < 2)
            {
                _choiceCandidateKey = key;
                _choiceCandidateChoices = new List<string>(choices);
                _choiceCandidateTries++;
                _lastChoiceSig = "";
                _pendingChoiceSig = snap.ChoicesSignature;
                _pendingChoiceSinceMs = nowMs;
                return;
            }
            _choiceCandidateKey = key;
            _choiceCandidateChoices = new List<string>(choices);
            _choiceCandidateTries = 0;
            _lastEmittedChoiceKey = key;
            _lastEmittedChoices = new List<string>(choices);
            _lastEmittedChoiceRects = new List<Rectangle>(snap.ChoiceRects);
            _recentEmittedChoices = new List<string>(choices);
            _recentEmittedChoiceMs = nowMs;
            SaveChoiceDebugFrame(frame, snap, "emitted");

            bool skipTrans = _paused && !forced;
            var ev = _store.EmitEvent("choices", "選択肢", string.Join("\n", choices.ToArray()), choices, null, null, "", skipTrans, forced);
            var h = EventEmitted;
            if (h != null) h(ev, skipTrans);
        }

        // Compares two choice sets with fuzzy Japanese OCR similarity.
        // Suppresses punctuation/dakuten jitter (same count) and subset flicker (e.g. 2->1->2),
        // while allowing genuinely new choices (e.g. 1->2 slide-in or a different menu) through.
        internal static bool IsSimilarChoiceSet(List<string> prev, List<string> cur, double threshold)
        {
            if (prev == null || cur == null || prev.Count == 0 || cur.Count == 0) return false;
            if (NormalizeKey(string.Join("||", prev.ToArray())) == NormalizeKey(string.Join("||", cur.ToArray())))
                return true;
            if (cur.Count > prev.Count) return false;
            double itemThresh = Math.Max(0.70, threshold);
            for (int i = 0; i < cur.Count; i++)
            {
                bool matched = false;
                for (int j = 0; j < prev.Count; j++)
                {
                    if (IsSimilarDialogueText(prev[j], cur[i], itemThresh))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched) return false;
            }
            return true;
        }

        private static bool SameChoiceLayout(List<Rectangle> a, List<Rectangle> b, int frameH)
        {
            if (a.Count != b.Count) return false;
            int tol = Math.Max(6, frameH / 80);
            for (int k = 0; k < a.Count; k++)
            {
                if (Math.Abs(a[k].Top - b[k].Top) > tol || Math.Abs(a[k].Bottom - b[k].Bottom) > tol) return false;
                if (Math.Abs(a[k].Left - b[k].Left) > tol * 2 || Math.Abs(a[k].Right - b[k].Right) > tol * 2) return false;
            }
            return true;
        }

        private static readonly System.Text.RegularExpressions.Regex TrailingDigitsRx =
            new System.Text.RegularExpressions.Regex(@"(\s+[0-9０-９]{1,2})+\s*$");

        // Choice number badge ("2 \"ここから…") read in front of the text
        private static readonly System.Text.RegularExpressions.Regex LeadingBadgeRx =
            new System.Text.RegularExpressions.Regex(@"^[0-9０-９]\s+");

        // Drop stray trailing digit tokens (" 0") that come from icons/counters at the bar edge
        private static string CleanChoiceText(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = TrailingDigitsRx.Replace(s.Trim(), "").Trim();
            return LeadingBadgeRx.Replace(s, "").Trim();
        }

        // Shared Japanese/CJK character ratio check used by both dialogue and choices across all games.
        internal static bool LooksLikeJapaneseText(string s, int minJpChars, double minRatio)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            int jp = 0, total = 0;
            foreach (char c in s)
            {
                if (!char.IsLetterOrDigit(c)) continue; // punctuation (……、？) is neutral
                total++;
                if ((c >= '\u3040' && c <= '\u30FF') || (c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF')) jp++;
            }
            return jp >= minJpChars && total > 0 && (double)jp / total >= minRatio;
        }

        // Drops stray non-Japanese HUD/OCR noise lines (e.g. "r", "2M", "62ms", "Lv.90", "19110/19110")
        // from multi-line Japanese dialogue/quest OCR output.
        internal static string FilterNonJapaneseNoiseLines(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var lines = s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var kept = new List<string>();
            foreach (var raw in lines)
            {
                string t = raw.Trim();
                if (t.Length == 0) continue;
                if (LooksLikeJapaneseText(t, 1, 0.30)) kept.Add(t);
            }
            return string.Join("\n", kept.ToArray()).Trim();
        }

        // Real choices are sentences: at least 2 Japanese chars, and mostly Japanese among letters/digits
        private static bool LooksLikeChoiceText(string s)
        {
            return LooksLikeJapaneseText(s, 2, 0.6);
        }

        // Keep a small rolling set of downscaled frames for diagnosing choice false positives
        private void SaveChoiceDebugFrame(Bitmap frame, DetectionSnapshot snap, string tag)
        {
            try
            {
                string dir = System.IO.Path.Combine(_store.StateDir, "debug");
                System.IO.Directory.CreateDirectory(dir);
                int w = Math.Min(1280, frame.Width);
                int h = (int)Math.Round(frame.Height * (double)w / frame.Width);
                double k = (double)w / frame.Width;
                var small = new Bitmap(w, h);
                using (var g = Graphics.FromImage(small))
                using (var pen = new Pen(tag == "emitted" ? Color.Lime : Color.Red, 2))
                {
                    g.DrawImage(frame, 0, 0, w, h);
                    foreach (var r in snap.ChoiceRects)
                        g.DrawRectangle(pen, (int)(r.X * k), (int)(r.Y * k), (int)(r.Width * k), (int)(r.Height * k));
                }
                string path = System.IO.Path.Combine(dir, string.Format("choices_{0:yyyyMMdd_HHmmss_fff}_{1}.png", DateTime.Now, tag));
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        using (small) small.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                        var files = System.IO.Directory.GetFiles(dir, "choices_*.png");
                        if (files.Length > 30)
                        {
                            Array.Sort(files, StringComparer.Ordinal);
                            for (int i = 0; i < files.Length - 30; i++) System.IO.File.Delete(files[i]);
                        }
                    }
                    catch { }
                });
            }
            catch { }
        }

        private static string StripUiArtifacts(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var lines = s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var kept = new List<string>();
            foreach (var raw in lines)
            {
                string t = raw.Trim();
                if (t.Equals("Space", StringComparison.OrdinalIgnoreCase)) continue;
                if (t.Equals("AUTO", StringComparison.OrdinalIgnoreCase)) continue;
                if (t.Equals("MENU", StringComparison.OrdinalIgnoreCase)) continue;
                kept.Add(t);
            }
            return string.Join("\n", kept.ToArray()).Trim();
        }

        private static string NormalizeKey(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (!char.IsWhiteSpace(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        // Collapses common Windows JP OCR jitter (ellipsis/dot run length, dakuten/handakuten drops, full/half punctuation).
        // Used only when the dialogue visual signature barely changed (<2% cells), so distinct lines are never swallowed.

        // Core CJK/kana/alphanumeric normalization (strips whitespace, punctuation, and combining dakuten/handakuten)
        // for robust OCR-jitter similarity matching across 3D animated backdrops.
        private static string NormalizeCoreText(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string decomp = s.Normalize(System.Text.NormalizationForm.FormKD);
            var sb = new System.Text.StringBuilder(decomp.Length);
            for (int i = 0; i < decomp.Length; i++)
            {
                char ch = decomp[i];
                if (char.IsWhiteSpace(ch) || ch == '\u3099' || ch == '\u309A') continue;
                if ((ch >= '\u3040' && ch <= '\u30FF') || (ch >= '\u4E00' && ch <= '\u9FFF') || char.IsLetterOrDigit(ch))
                    sb.Append(ch);
            }
            return sb.ToString();
        }

        private static double LevenshteinSim(string a, string b)
        {
            int m = a.Length, n = b.Length;
            if (m == 0 && n == 0) return 1.0;
            if (m == 0 || n == 0) return 0.0;
            var dp = new int[n + 1];
            for (int j = 0; j <= n; j++) dp[j] = j;
            for (int i = 1; i <= m; i++)
            {
                int prev = dp[0];
                dp[0] = i;
                char ca = a[i - 1];
                for (int j = 1; j <= n; j++)
                {
                    int tmp = dp[j];
                    int cost = (ca == b[j - 1]) ? 0 : 1;
                    int del = dp[j] + 1;
                    int ins = dp[j - 1] + 1;
                    int sub = prev + cost;
                    dp[j] = del < ins ? (del < sub ? del : sub) : (ins < sub ? ins : sub);
                    prev = tmp;
                }
            }
            return 1.0 - (double)dp[n] / Math.Max(m, n);
        }

        private static void BigramSimilarity(string prev, string cur, out double dice, out double curContainedInPrev)
        {
            if (prev.Length < 2 || cur.Length < 2)
            {
                double ls = LevenshteinSim(prev, cur);
                dice = ls;
                curContainedInPrev = (cur.Length <= prev.Length) ? ls : 0.0;
                return;
            }
            var prevMap = new Dictionary<int, int>(prev.Length);
            int prevTot = prev.Length - 1;
            for (int i = 0; i < prevTot; i++)
            {
                int k = (prev[i] << 16) | prev[i + 1];
                int c;
                prevMap.TryGetValue(k, out c);
                prevMap[k] = c + 1;
            }
            int inter = 0;
            int curTot = cur.Length - 1;
            for (int i = 0; i < curTot; i++)
            {
                int k = (cur[i] << 16) | cur[i + 1];
                int c;
                if (prevMap.TryGetValue(k, out c) && c > 0)
                {
                    inter++;
                    prevMap[k] = c - 1;
                }
            }
            dice = (2.0 * inter) / (prevTot + curTot);
            curContainedInPrev = (cur.Length <= prev.Length && curTot > 0) ? ((double)inter / curTot) : 0.0;
        }

        // Compares previous emitted dialogue vs new OCR body using combined Levenshtein + character-bigram Dice
        // (immune to Windows OCR line-order swaps) + shorter-subset containment (catches dropped-line flicker
        // while still allowing typewriter/full-line expansion).
        internal static bool IsSimilarDialogueText(string prevText, string curText, double threshold)
        {
            string a = NormalizeCoreText(prevText);
            string b = NormalizeCoreText(curText);
            if (a.Length == 0 || b.Length == 0) return false;
            if (a == b) return true;
            if (Math.Min(a.Length, b.Length) < 6)
                return LevenshteinSim(a, b) >= Math.Max(0.85, threshold);

            // Allow genuine typewriter / wrapped 2nd-line expansion (e.g. line 1 emitted, then short line 2 "1500℃だ。" appears)
            if (b.Length >= a.Length + 3)
            {
                string bHead = b.Substring(0, a.Length);
                if (LevenshteinSim(a, bHead) >= 0.80)
                    return false;
            }

            double dice, contain;
            BigramSimilarity(a, b, out dice, out contain);
            if (b.Length <= a.Length && contain >= Math.Max(0.80, threshold + 0.08))
                return true;
            if (dice >= threshold) return true;
            return LevenshteinSim(a, b) >= threshold;
        }

        private static string NormalizeOcrJitterKey(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string decomp = s.Normalize(System.Text.NormalizationForm.FormD);
            var sb = new System.Text.StringBuilder(decomp.Length);
            bool lastDot = false;
            foreach (char ch in decomp)
            {
                if (char.IsWhiteSpace(ch)) continue;
                if (ch == '\u3099' || ch == '\u309A') continue; // combining dakuten / handakuten
                char c = ch;
                if (c == '（') c = '(';
                else if (c == '）') c = ')';
                else if (c == '！') c = '!';
                else if (c == '？') c = '?';
                else if (c == '～' || c == '〜') c = '~';
                if (c == '・' || c == '･' || c == '…' || c == '‥' || c == '.')
                {
                    if (!lastDot) { sb.Append('…'); lastDot = true; }
                    continue;
                }
                lastDot = false;
                sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
