using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace GameTranslator
{
    public class RoiRect
    {
        public double x { get; set; }
        public double y { get; set; }
        public double w { get; set; }
        public double h { get; set; }

        public Rectangle ToPixels(Rectangle client)
        {
            int px = (int)Math.Round(client.Width * x);
            int py = (int)Math.Round(client.Height * y);
            int pw = Math.Max(1, (int)Math.Round(client.Width * w));
            int ph = Math.Max(1, (int)Math.Round(client.Height * h));
            if (px < 0) px = 0;
            if (py < 0) py = 0;
            if (px + pw > client.Width) pw = Math.Max(1, client.Width - px);
            if (py + ph > client.Height) ph = Math.Max(1, client.Height - py);
            return new Rectangle(px, py, pw, ph);
        }
    }

    public class RoiSet
    {
        public RoiRect speaker { get; set; }
        public RoiRect dialogue { get; set; }
        public RoiRect choices_search { get; set; }
    }

    public class BlueArchiveConfig
    {
        public double divider_y { get; set; }
        public double divider_x_start { get; set; }
        public double divider_x_end { get; set; }
        public double divider_search_half_ratio { get; set; }
        public double divider_min_jump { get; set; }
        public double divider_min_coverage { get; set; }
        public double bottom_max_avg_luma { get; set; }
        public double min_white_text_ratio { get; set; }
        public int choice_min_luma { get; set; }
        public int choice_max_saturation { get; set; }
        public double choice_min_row_coverage { get; set; }
        public double choice_min_row_coverage_weak { get; set; }
        public double choice_min_height_ratio { get; set; }
        public double choice_max_height_ratio { get; set; }
        public double choice_min_width_ratio { get; set; }
        public double choice_max_center_offset_ratio { get; set; }

        public BlueArchiveConfig()
        {
            divider_y = 0.7825;
            divider_x_start = 0.12;
            divider_x_end = 0.88;
            divider_search_half_ratio = 0.012;
            divider_min_jump = 28.0;
            divider_min_coverage = 0.55;
            bottom_max_avg_luma = 125.0;
            min_white_text_ratio = 0.0008;
            choice_min_luma = 205;
            choice_max_saturation = 35;
            choice_min_row_coverage = 0.65;
            choice_min_row_coverage_weak = 0.30;
            choice_min_height_ratio = 0.028;
            choice_max_height_ratio = 0.095;
            choice_min_width_ratio = 0.30;
            choice_max_center_offset_ratio = 0.12;
        }
    }

    public class GameProfile
    {
        public string id { get; set; }
        public string name { get; set; }
        public string glossary_extends { get; set; }
        public List<string> process_names { get; set; }
        public List<string> window_title_contains { get; set; }
        public string source_lang { get; set; }
        public string target_lang { get; set; }
        public int poll_ms { get; set; }
        public int settle_ms { get; set; }
        public int ocr_target_height { get; set; }
        public string detector { get; set; }
        public RoiSet rois { get; set; }
        public BlueArchiveConfig blue_archive { get; set; }
        // Free-form per-detector parameters (e.g. "detector_config": { "choice_min_luma": 200 }).
        public Dictionary<string, object> detector_config { get; set; }

        public double Cfg(string key, double fallback)
        {
            object v;
            if (detector_config == null || !detector_config.TryGetValue(key, out v) || v == null) return fallback;
            try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        public GameProfile()
        {
            id = "blue_archive";
            name = "Blue Archive";
            process_names = new List<string>();
            window_title_contains = new List<string>();
            source_lang = "ja";
            target_lang = "zh-Hant-TW";
            poll_ms = 150;
            settle_ms = 260;
            ocr_target_height = 380;
            detector = "blue_archive";
            rois = new RoiSet();
            blue_archive = new BlueArchiveConfig();
            detector_config = new Dictionary<string, object>();
        }
    }

    public class OcrEvent
    {
        public int id { get; set; }
        public string timestamp { get; set; }
        public string game { get; set; }
        public string type { get; set; } // "dialogue", "choices", "snip"
        public string speaker { get; set; }
        public string jp { get; set; }
        public List<string> choices { get; set; }
        public string image_path { get; set; }
        public string note { get; set; }
        public string question { get; set; }
        public string target_tier { get; set; }
        public string ocr_engine { get; set; }
        public bool ocr_fallback { get; set; }
        public string ocr_fallback_reason { get; set; }
        public Dictionary<string, string> matched_terms { get; set; }
        public List<string> recent_context { get; set; }

        public OcrEvent()
        {
            choices = new List<string>();
            matched_terms = new Dictionary<string, string>();
            recent_context = new List<string>();
        }
    }

    public class HistorySnippet
    {
        public int id { get; set; }
        public string type { get; set; }
        public string speaker { get; set; }
        public string speaker_zh { get; set; }
        public string jp { get; set; }
        public string zh { get; set; }
        public List<string> choices { get; set; }
        public List<string> choices_zh { get; set; }
    }

    public class TranslationReply
    {
        public int id { get; set; }
        public string speaker_zh { get; set; }
        public string zh { get; set; }
        public string jp_fixed { get; set; }
        public List<string> choices_zh { get; set; }
        public string answer { get; set; }
        public string notes { get; set; }
    }

    public class HistoryEntry
    {
        public int id { get; set; }
        public string timestamp { get; set; }
        public string game { get; set; }
        public string type { get; set; }
        public string speaker { get; set; }
        public string speaker_zh { get; set; }
        public string jp { get; set; }
        public string jp_fixed { get; set; }
        public string zh { get; set; }
        public List<string> choices { get; set; }
        public List<string> choices_zh { get; set; }
        public string image_path { get; set; }
        public string notes { get; set; }

        public HistoryEntry()
        {
            choices = new List<string>();
            choices_zh = new List<string>();
        }
    }

    public class GlossaryFile
    {
        public string game { get; set; }
        public string notes { get; set; }
        public Dictionary<string, string> terms { get; set; }

        public GlossaryFile()
        {
            terms = new Dictionary<string, string>();
        }
    }

    public class CurrentState
    {
        public string game { get; set; }
        public string game_name { get; set; }
        public string status { get; set; }
        public string backend_id { get; set; }
        public string backend_label { get; set; }
        public string ocr_engine { get; set; }
        public bool ocr_fallback { get; set; }
        public string ocr_fallback_reason { get; set; }
        public string history_file { get; set; }
        public string history_name { get; set; }
        public string updated_at { get; set; }
        public HistoryEntry current_dialogue { get; set; }
        public HistoryEntry current_choices { get; set; }
        public int pending_event_id { get; set; }
        public int pid { get; set; }
    }

    public class PinnedItem
    {
        public int pin_id { get; set; }
        public bool consumed { get; set; }
        public string kind { get; set; } // "snip" or "backlog"
        public string timestamp { get; set; }
        public string game { get; set; }
        public int event_id { get; set; }
        public string speaker { get; set; }
        public string ocr_text { get; set; }
        public string zh { get; set; }
        public string question { get; set; }
        public string answer { get; set; }
        public string image_path { get; set; }
        public int[] rect { get; set; }
        public HistoryEntry current_dialogue { get; set; }
        public List<string> recent_history { get; set; }

        public PinnedItem()
        {
            recent_history = new List<string>();
        }
    }

    public class ControlCommand
    {
        public string action { get; set; } // "stop", "pause", "resume", "rescan", "clear", "snip", "reload_profile", "reset_pos"
        public string arg { get; set; }
    }

    public class UiPrefs
    {
        public bool has_position { get; set; }
        public int left { get; set; }
        public int top { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public double font_size { get; set; }
        public bool topmost { get; set; }
        public bool auto_copy_snip { get; set; }
        public string backend_id { get; set; }
        public string display_mode { get; set; } // "secondary", "bilingual", "cover"
        public string note_file_path { get; set; }
        public bool note_collapsed { get; set; }

        public UiPrefs()
        {
            font_size = 18.0;
            topmost = true;
            auto_copy_snip = true;
            backend_id = "subagent_lite";
            display_mode = "bilingual";
            note_file_path = "";
            note_collapsed = false;
        }
    }

    public static class JsonUtil
    {
        private static JavaScriptSerializer CreateSerializer()
        {
            var js = new JavaScriptSerializer();
            js.MaxJsonLength = 16 * 1024 * 1024;
            return js;
        }

        public static string Serialize(object obj)
        {
            return CreateSerializer().Serialize(obj);
        }

        public static T Deserialize<T>(string json)
        {
            return CreateSerializer().Deserialize<T>(json);
        }

        public static T LoadFile<T>(string path) where T : class
        {
            if (!File.Exists(path)) return null;
            string text = File.ReadAllText(path, Encoding.UTF8);
            return Deserialize<T>(text);
        }

        public static void WriteAtomic(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            string tmp = path + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                    return;
                }
                catch
                {
                    System.Threading.Thread.Sleep(20);
                }
            }
            try { File.Copy(tmp, path, true); File.Delete(tmp); } catch { }
        }
    }
}
