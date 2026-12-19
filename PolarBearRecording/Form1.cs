using Microsoft.Win32;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace PolarBearRecording
{
    public partial class Form1 : Form
    {
        // ================= 公开接口 =================
        public static class CustomConfig
        {
            public static int WindowRadius = 14;
            public static Color ThemeBg = Color.FromArgb(24, 26, 30);
            public static Color ThemeFg = Color.White;
            public static Color AccentGreen = Color.FromArgb(46, 160, 67);
            public static Color AccentOrange = Color.FromArgb(210, 153, 34);
            public static Color AccentBlue = Color.FromArgb(56, 139, 253);
            public static Color AccentRed = Color.FromArgb(218, 54, 51);
            public static Color AccentGray = Color.FromArgb(70, 74, 82);
            public static Color PanelBorder = Color.FromArgb(52, 56, 64);
        }

        public static class Plugins
        {
            public static Action<Form>? OnFormLoad;
            public static Action<Form>? OnSettingsLoad;
            public static Action<Graphics, Rectangle>? OnCustomPaint;
        }

        // ================= 通用硬件评估 =================
        public static class HardwareAutoTuner
        {
            public static int Bitrate = 2500;
            public static int Fps = 30;
            public static bool UseHardware = true;
            public static bool LowLoad = false;
            public static string Tier = "标准";
            // 采集画面像素上限：低于这个像素数的屏幕按原生分辨率录，超过的自动降采样（GPU 双线性缩放，不吃 CPU）

            public static void Analyze()
            {
                int cores = Environment.ProcessorCount;
                long ramGb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024L * 1024L * 1024L);
                int driverYear = GetGpuDriverYear();
                bool avx2 = System.Runtime.Intrinsics.X86.Avx2.IsSupported;
                bool oldDriver = driverYear > 0 && driverYear < 2021;

                if (cores <= 4 || ramGb <= 8 || oldDriver)
                {
                    Bitrate = 4500;
                    Fps = 24;
                    UseHardware = false;
                    LowLoad = true;
                    Tier = "低配省流";
                }
                else if (cores >= 8 && ramGb >= 16 && avx2 && !oldDriver)
                {
                    Bitrate = 8000;
                    Fps = 30;
                    UseHardware = true;
                    LowLoad = false;
                    Tier = "高配均衡";
                }
                else
                {
                    Bitrate = 6000;
                    Fps = 30;
                    UseHardware = !oldDriver;
                    LowLoad = false;
                    Tier = "中配标准";
                }
            }

            private static int GetGpuDriverYear()
            {
                try
                {
                    using (var baseKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                    {
                        if (baseKey == null) return 0;
                        foreach (var sub in baseKey.GetSubKeyNames())
                        {
                            if (sub.Length != 4 || sub[0] != '0') continue; // 只看 0000、0001… 实例键
                            using (var k = baseKey.OpenSubKey(sub))
                            {
                                if (k == null) continue;
                                string date = k.GetValue("DriverDate")?.ToString() ?? "";
                                if (DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d))
                                    return d.Year;
                            }
                        }
                    }
                }
                catch { }
                return 0;
            }
        }

        // ================= 控件与状态 =================
        private RoundedButton btnStart, btnPause, btnResume, btnStop, btnMic, btnSystemSound, btnSettings;
        private RoundedButton btnMin, btnClose;
        private Label lblTime;
        private System.Windows.Forms.Timer? uiTimer;
        private System.Diagnostics.Stopwatch sw = new System.Diagnostics.Stopwatch();

        private volatile bool isRecording = false, isPaused = false;
        private bool micOn = false, sysOn = true;
        private string saveDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        private string language = "简体中文";
        private Keys hkStart = Keys.F9, hkPause = Keys.F10, hkStop = Keys.F11, hkToggle = Keys.F8;

        public Dictionary<string, Dictionary<string, string>> langDict = new Dictionary<string, Dictionary<string, string>>();

        private ID3D11Device? _d3dDevice;
        private ID3D11DeviceContext? _d3dContext;
        private ID3D11Texture2D? _staging;
        private Size _outSize;
        private IDXGIAdapter1? _adapter;
        private int _outputIndex = 0;
        private Size _captureSize;
        private IDXGIOutputDuplication? _duplication;
        private Mp4Writer? _writer;
        private Thread? _captureThread;
        private string _outputBase = "";
        private string _outputFile = "";
        private int _segmentIndex = 1;
        private long _segmentStartMs = 0;
        private ManualResetEventSlim? _captureInitDone;
        private byte[]? _frameBuffer;
        private long _lastWriteMs = -1;
        private long _lastTimestamp = 0;
        private volatile string? _captureError = null;
        private readonly ConcurrentQueue<byte[]> _audioQueue = new ConcurrentQueue<byte[]>();
        private readonly List<byte> _audioPending = new List<byte>(65536);
        private NaudioRecorder? _audioRecorder;
        private long _audioTimestamp100ns = 0;
        private volatile bool _audioActive = false;
        private volatile string _perfText = "";
        private Thread? _audioThread;
        private volatile bool _audioWriting = false;
        private readonly AutoResetEvent _audioSignal = new AutoResetEvent(false);
        private bool _audioFailReported = false;
        private const int AudioSampleRate = 48000;

        private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
        private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);

        [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, ref RECT lParam);
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();

        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

        private const int WM_HOTKEY = 0x0312;
        private const int ID_HK_START = 100, ID_HK_PAUSE = 101, ID_HK_STOP = 102, ID_HK_TOGGLE = 103;

        public Form1()
        {
            InitLanguages();
            LoadSettings();
            if (string.IsNullOrWhiteSpace(saveDir)) saveDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            HardwareAutoTuner.Analyze();
            this.Text = L("app_title");
            this.StartPosition = FormStartPosition.CenterScreen;
            this.FormBorderStyle = FormBorderStyle.None;
            this.BackColor = CustomConfig.ThemeBg;
            this.ForeColor = CustomConfig.ThemeFg;
            this.Font = new Font("Microsoft YaHei UI", 9.5F);
            this.DoubleBuffered = true;

            this.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    RECT r = default;
                    SendMessage(this.Handle, 0xA1, 0x2, ref r);
                }
            };

            lblTime = new Label
            {
                AutoSize = false,
                Size = new Size(120, 22),
                Text = "00:00:00",
                Font = new Font("Consolas", 11F, FontStyle.Bold),
                ForeColor = Color.FromArgb(180, 190, 200),
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleCenter
            };

            btnStart = new RoundedButton { Accent = CustomConfig.AccentGreen };
            btnPause = new RoundedButton { Accent = CustomConfig.AccentOrange };
            btnResume = new RoundedButton { Accent = CustomConfig.AccentBlue };
            btnStop = new RoundedButton { Accent = CustomConfig.AccentRed };
            btnMic = new RoundedButton { Accent = CustomConfig.AccentGray };
            btnSystemSound = new RoundedButton { Accent = CustomConfig.AccentGray };
            btnSettings = new RoundedButton { Accent = CustomConfig.AccentGray };
            btnMin = new RoundedButton { Text = "—", Accent = Color.FromArgb(60, 64, 72) };
            btnClose = new RoundedButton { Text = "✕", Accent = Color.FromArgb(60, 64, 72) };

            btnMin.Click += (s, e) => this.WindowState = FormWindowState.Minimized;
            btnClose.Click += (s, e) => this.Close();
            btnStart.Click += (s, e) => StartRec();
            btnPause.Click += (s, e) => PauseRec();
            btnResume.Click += (s, e) => ResumeRec();
            btnStop.Click += (s, e) => StopRec();
            btnMic.Click += (s, e) => ToggleMic();
            btnSystemSound.Click += (s, e) => ToggleSys();
            btnSettings.Click += (s, e) => OpenSettings();

            Controls.AddRange(new Control[] { lblTime, btnStart, btnPause, btnResume, btnStop, btnMic, btnSystemSound, btnSettings, btnMin, btnClose });

            ApplyLanguage();
            UpdateUI();
            RegisterGlobalHotkeys();
            Plugins.OnFormLoad?.Invoke(this);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = RoundRectHelper.Get(new Rectangle(0, 0, Width - 1, Height - 1), CustomConfig.WindowRadius))
            {
                using (var bgBrush = new SolidBrush(CustomConfig.ThemeBg)) e.Graphics.FillPath(bgBrush, path);
                using (var pen = new Pen(CustomConfig.PanelBorder, 1.2f)) e.Graphics.DrawPath(pen, path);
            }
            Plugins.OnCustomPaint?.Invoke(e.Graphics, this.ClientRectangle);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width > 0 && Height > 0)
            {
                using (var path = RoundRectHelper.Get(new Rectangle(0, 0, Width, Height), CustomConfig.WindowRadius))
                {
                    var old = this.Region;
                    this.Region = new Region(path);
                    old?.Dispose();
                }
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == ID_HK_START) StartRec();
                else if (id == ID_HK_PAUSE) { if (isPaused) ResumeRec(); else PauseRec(); }
                else if (id == ID_HK_STOP) StopRec();
                else if (id == ID_HK_TOGGLE) this.Visible = !this.Visible;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            UnregisterAllHotkeys();
            StopRecInternal();
            base.OnFormClosed(e);
        }

        private static Keys SanitizeHotkey(Keys k)
        {
            Keys baseKey = k & Keys.KeyCode & ~(Keys.Control | Keys.Alt | Keys.Shift);
            if (baseKey == Keys.None || HotkeyTextBox.IsModifierKey(baseKey)) return Keys.None;
            return (baseKey & Keys.KeyCode) | (k & (Keys.Control | Keys.Alt | Keys.Shift));
        }

        private void UnregisterAllHotkeys()
        {
            try
            {
                UnregisterHotKey(this.Handle, ID_HK_START);
                UnregisterHotKey(this.Handle, ID_HK_PAUSE);
                UnregisterHotKey(this.Handle, ID_HK_STOP);
                UnregisterHotKey(this.Handle, ID_HK_TOGGLE);
            }
            catch { }
        }

        private List<string> RegisterGlobalHotkeys()
        {
            var failed = new List<string>();
            UnregisterAllHotkeys();

            var defs = new (int Id, Keys Key, string NameKey)[]
            {
                (ID_HK_START, hkStart, "hk_start"),
                (ID_HK_PAUSE, hkPause, "hk_pause"),
                (ID_HK_STOP, hkStop, "hk_stop"),
                (ID_HK_TOGGLE, hkToggle, "hk_toggle"),
            };
            var used = new Dictionary<string, string>();

            foreach (var def in defs)
            {
                string action = L(def.NameKey);
                Keys key = SanitizeHotkey(def.Key);
                if (key == Keys.None) continue;

                uint mod = 0;
                if ((key & Keys.Control) == Keys.Control) mod |= 0x0002;
                if ((key & Keys.Alt) == Keys.Alt) mod |= 0x0001;
                if ((key & Keys.Shift) == Keys.Shift) mod |= 0x0004;
                Keys baseKey = key & Keys.KeyCode & ~(Keys.Control | Keys.Alt | Keys.Shift);
                uint vk = (uint)baseKey;
                if (vk == 0) continue;

                string keyText = HotkeyTextBox.FormatKey(key);
                string combo = mod + ":" + vk;
                if (used.ContainsKey(combo))
                {
                    failed.Add($"{action} ({keyText}) 与“{used[combo]}”重复");
                    continue;
                }
                if (RegisterHotKey(this.Handle, def.Id, mod, vk))
                    used[combo] = action;
                else
                    failed.Add($"{action} ({keyText}) 被其他程序占用");
            }
            return failed;
        }

        // ================= 设置持久化（极小 INI，不依赖第三方库） =================
        private static string SettingsFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PolarBearRecording", "settings.ini");

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile)) return;
                foreach (var line in File.ReadAllLines(SettingsFile, Encoding.UTF8))
                {
                    int idx = line.IndexOf('=');
                    if (idx <= 0) continue;
                    string k = line.Substring(0, idx).Trim();
                    string v = line.Substring(idx + 1);
                    switch (k)
                    {
                        case "saveDir": if (!string.IsNullOrWhiteSpace(v)) saveDir = v; break;
                        case "language": if (langDict.ContainsKey(v)) language = v; break;
                        case "hkStart": if (int.TryParse(v, out int a)) hkStart = (Keys)a; break;
                        case "hkPause": if (int.TryParse(v, out int b)) hkPause = (Keys)b; break;
                        case "hkStop": if (int.TryParse(v, out int c)) hkStop = (Keys)c; break;
                        case "hkToggle": if (int.TryParse(v, out int d)) hkToggle = (Keys)d; break;
                    }
                }
                hkStart = SanitizeHotkey(hkStart);
                hkPause = SanitizeHotkey(hkPause);
                hkStop = SanitizeHotkey(hkStop);
                hkToggle = SanitizeHotkey(hkToggle);
                if (hkToggle == Keys.F12) hkToggle = Keys.F8;
            }
            catch { }
        }

        private void SaveSettings()
        {
            try
            {
                string? dir = Path.GetDirectoryName(SettingsFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllLines(SettingsFile, new[]
                {
                    "saveDir=" + saveDir,
                    "language=" + language,
                    "hkStart=" + (int)hkStart,
                    "hkPause=" + (int)hkPause,
                    "hkStop=" + (int)hkStop,
                    "hkToggle=" + (int)hkToggle,
                }, Encoding.UTF8);
            }
            catch { }
        }

        private void InitLanguages()
        {
            langDict["简体中文"] = MakeDict("北极熊录制", "开始", "暂停", "继续", "结束", "麦克风(开)", "麦克风(关)", "屏幕声音(开)", "屏幕声音(关)", "设置", "已暂停", "常规设置", "快捷键", "录制", "语言", "保存并关闭", "录像路径", "浏览", "开始录制", "暂停/继续", "结束录制", "显示/隐藏");
            langDict["繁體中文"] = MakeDict("北極熊錄製", "開始", "暫停", "繼續", "結束", "麥克風(開)", "麥克風(關)", "螢幕聲音(開)", "螢幕聲音(關)", "設定", "已暫停", "一般設定", "快捷鍵", "錄製", "語言", "儲存並關閉", "錄影路徑", "瀏覽", "開始錄製", "暫停/繼續", "結束錄製", "顯示/隱藏");
            langDict["English"] = MakeDict("Polar Bear Recording", "Start", "Pause", "Resume", "Stop", "Mic (On)", "Mic (Off)", "SysAudio (On)", "SysAudio (Off)", "Settings", "Paused", "General", "Hotkeys", "Record", "Language", "Save & Close", "Save Path", "Browse", "Start Rec", "Pause/Resume", "Stop Rec", "Show/Hide");
            langDict["हिन्दी"] = MakeDict("पोलर बियर रिकॉर्डिंग", "शुरू", "रोकें", "जारी रखें", "समाप्त", "माइक (चालू)", "माइक (बंद)", "सिस्टम ध्वनि (चालू)", "सिस्टम ध्वनि (बंद)", "सेटिंग्स", "रुका हुआ", "सामान्य", "हॉटकी", "रिकॉर्ड", "भाषा", "सहेजें और बंद करें", "रिकॉर्डिंग पथ", "ब्राउज़", "रिकॉर्डिंग शुरू", "रोकें/जारी रखें", "रिकॉर्डिंग रोकें", "दिखाएँ/छिपाएँ");
            langDict["Español"] = MakeDict("Grabación Oso Polar", "Iniciar", "Pausar", "Reanudar", "Detener", "Micrófono (On)", "Micrófono (Off)", "Sonido Sistema (On)", "Sonido Sistema (Off)", "Configuración", "Pausado", "General", "Atajos", "Grabar", "Idioma", "Guardar y Cerrar", "Ruta de Grabación", "Examinar", "Iniciar Grabación", "Pausar/Reanudar", "Detener Grabación", "Mostrar/Ocultar");
            langDict["العربية"] = MakeDict("تسجيل الدب القطبي", "بدء", "إيقاف مؤقت", "استئناف", "إيقاف", "ميكروفون (تشغيل)", "ميكروفون (إيقاف)", "صوت النظام (تشغيل)", "صوت النظام (إيقاف)", "الإعدادات", "متوقف مؤقتاً", "عام", "اختصارات", "تسجيل", "اللغة", "حفظ وإغلاق", "مسار التسجيل", "استعراض", "بدء التسجيل", "إيقاف/استئناف", "إيقاف التسجيل", "إظهار/إخفاء");
            langDict["Français"] = MakeDict("Enregistrement Ours Polaire", "Démarrer", "Pause", "Reprendre", "Arrêter", "Micro (On)", "Micro (Off)", "Son Système (On)", "Son Système (Off)", "Paramètres", "En pause", "Général", "Raccourcis", "Enregistrer", "Langue", "Enregistrer et fermer", "Chemin d'enregistrement", "Parcourir", "Démarrer l'enregistrement", "Pause/Reprendre", "Arrêter l'enregistrement", "Afficher/Masquer");
            langDict["বাংলা"] = MakeDict("পোলার বিয়ার রেকর্ডিং", "শুরু", "বিরতি", "আবার শুরু", "থামুন", "মাইক (চালু)", "মাইক (বন্ধ)", "সিস্টেম শব্দ (চালু)", "সিস্টেম শব্দ (বন্ধ)", "সেটিংস", "বিরত", "সাধারণ", "হটকি", "রেকর্ড", "ভাষা", "সংরক্ষণ ও বন্ধ", "রেকর্ডিং পথ", "ব্রাউজ", "রেকর্ডিং শুরু", "বিরতি/আবার শুরু", "রেকর্ডিং বন্ধ", "দেখান/লুকান");
            langDict["Português"] = MakeDict("Gravação Urso Polar", "Iniciar", "Pausar", "Continuar", "Parar", "Microfone (On)", "Microfone (Off)", "Som do Sistema (On)", "Som do Sistema (Off)", "Configurações", "Pausado", "Geral", "Atalhos", "Gravar", "Idioma", "Salvar e Fechar", "Caminho de Gravação", "Procurar", "Iniciar Gravação", "Pausar/Continuar", "Parar Gravação", "Mostrar/Ocultar");
            langDict["Bahasa Indonesia"] = MakeDict("Rekaman Beruang Kutub", "Mulai", "Jeda", "Lanjutkan", "Berhenti", "Mikrofon (On)", "Mikrofon (Off)", "Suara Sistem (On)", "Suara Sistem (Off)", "Pengaturan", "Dijeda", "Umum", "Pintasan", "Rekam", "Bahasa", "Simpan & Tutup", "Jalur Rekaman", "Telusuri", "Mulai Rekam", "Jeda/Lanjutkan", "Hentikan Rekam", "Tampilkan/Sembunyikan");
            langDict["اردو"] = MakeDict("پولر بیئر ریکارڈنگ", "شروع", "وقفہ", "جاری رکھیں", "ختم", "مائیک (آن)", "مائیک (آف)", "سسٹم آواز (آن)", "سسٹم آواز (آف)", "ترتیبات", "وقفہ", "عام", "شارٹ کٹ", "ریکارڈ", "زبان", "محفوظ اور بند کریں", "ریکارڈنگ راستہ", "براؤز", "ریکارڈنگ شروع", "وقفہ/جاری رکھیں", "ریکارڈنگ روکیں", "دکھائیں/چھپائیں");
            langDict["Русский"] = MakeDict("Запись Полярного Медведя", "Старт", "Пауза", "Продолжить", "Стоп", "Микрофон (Вкл)", "Микрофон (Выкл)", "Звук Системы (Вкл)", "Звук Системы (Выкл)", "Настройки", "Пауза", "Общие", "Горячие клавиши", "Запись", "Язык", "Сохранить и закрыть", "Путь записи", "Обзор", "Начать запись", "Пауза/Продолжить", "Остановить запись", "Показать/Скрыть");
            langDict["Deutsch"] = MakeDict("Polarbär-Aufnahme", "Start", "Pause", "Fortsetzen", "Stopp", "Mikrofon (An)", "Mikrofon (Aus)", "Systemton (An)", "Systemton (Aus)", "Einstellungen", "Pausiert", "Allgemein", "Tastenkürzel", "Aufnahme", "Sprache", "Speichern & Schließen", "Aufnahmepfad", "Durchsuchen", "Aufnahme starten", "Pause/Fortsetzen", "Aufnahme stoppen", "Anzeigen/Verstecken");
            langDict["日本語"] = MakeDict("ホッキョクグマ録画", "開始", "一時停止", "再開", "停止", "マイク(オン)", "マイク(オフ)", "システム音(オン)", "システム音(オフ)", "設定", "一時停止中", "一般", "ショートカット", "録画", "言語", "保存して閉じる", "保存先", "参照", "録画開始", "一時停止/再開", "録画停止", "表示/非表示");
            langDict["한국어"] = MakeDict("북극곰 녹화", "시작", "일시정지", "재개", "중지", "마이크(켜짐)", "마이크(꺼짐)", "시스템 소리(켜짐)", "시스템 소리(꺼짐)", "설정", "일시정지됨", "일반", "단축키", "녹화", "언어", "저장 후 닫기", "녹화 경로", "찾아보기", "녹화 시작", "일시정지/재개", "녹화 중지", "표시/숨기기");
            langDict["မြန်မာ"] = MakeDict("ပိုလာဝက်ဝံ မှတ်တမ်းတင်ခြင်း", "စတင်", "ခေတ္တရပ်", "ဆက်လုပ်", "ရပ်", "မိုက်(ဖွင့်)", "မိုက်(ပိတ်)", "စနစ်အသံ(ဖွင့်)", "စနစ်အသံ(ပိတ်)", "ဆက်တင်များ", "ခေတ္တရပ်ထား", "အထွေထွေ", "ခလုတ်တို", "မှတ်တမ်းတင်", "ဘာသာစကား", "သိမ်းပြီးပိတ်", "မှတ်တမ်းတင်လမ်းကြောင်း", "ရှာဖွေ", "မှတ်တမ်းတင်စတင်", "ရပ်/ဆက်လုပ်", "မှတ်တမ်းတင်ရပ်", "ပြ/ဖျောက်");
            langDict["ខ្មែរ"] = MakeDict("ការថតរូបភាពខ្លាឃ្មុំផ្សេង", "ចាប់ផ្តើម", "ផ្អាក", "បន្ត", "បញ្ឈប់", "មីក្រូ(បើក)", "មីក្រូ(បិទ)", "សំឡេងប្រព័ន្ធ(បើក)", "សំឡេងប្រព័ន្ធ(បិទ)", "ការកំណត់", "ផ្អាក", "ទូទៅ", "គ្រាប់ចុចផ្លូវកាត់", "ថត", "ភាសា", "រក្សាទុក និងបិទ", "ផ្លូវថត", "រុករក", "ចាប់ផ្តើមថត", "ផ្អាក/បន្ត", "បញ្ឈប់ការថត", "បង្ហាញ/លាក់");
        }

        private Dictionary<string, string> MakeDict(params string[] v)
        {
            string[] k = { "app_title", "start", "pause", "resume", "stop", "mic_on", "mic_off", "sys_on", "sys_off", "settings", "paused", "general", "hotkeys", "record", "language", "save", "path", "browse", "hk_start", "hk_pause", "hk_stop", "hk_toggle" };
            var d = new Dictionary<string, string>();
            for (int i = 0; i < k.Length && i < v.Length; i++) d[k[i]] = v[i];
            return d;
        }

        public string L(string key) => langDict.ContainsKey(language) && langDict[language].ContainsKey(key) ? langDict[language][key] : key;

        private void UpdateUI()
        {
            btnStart.Enabled = !isRecording;
            btnPause.Enabled = isRecording && !isPaused;
            btnResume.Enabled = isRecording && isPaused;
            btnStop.Enabled = isRecording;
        }

        private void ToggleMic() { micOn = !micOn; btnMic.Text = (micOn ? "🎤 " : "🔇 ") + L(micOn ? "mic_on" : "mic_off"); AutoLayoutButtons(); }
        private void ToggleSys() { sysOn = !sysOn; btnSystemSound.Text = "🖥 " + L(sysOn ? "sys_on" : "sys_off"); AutoLayoutButtons(); }

        // ================= 录制：DXGI 桌面复制 + Media Foundation =================

        private void InitGraphics()
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            Exception? last = null;
            for (int ai = 0; ai < 16 && _duplication == null; ai++)
            {
                if (factory.EnumAdapters1((uint)ai, out IDXGIAdapter1 adapter).Failure) break;
                ID3D11Device? dev = null;
                ID3D11DeviceContext? ctx = null;
                bool deviceOk = false;
                try
                {
                    D3D11.D3D11CreateDevice(adapter, DriverType.Hardware, DeviceCreationFlags.BgraSupport, null!, out dev, out ctx).CheckError();
                    deviceOk = true;
                }
                catch (Exception ex) { last = ex; }
                if (deviceOk && TryAttachToOutput(dev!, adapter, out int outIdx, out Size sz, out IDXGIOutputDuplication? dup, ref last))
                {
                    _adapter = adapter;
                    _d3dDevice = dev;
                    _d3dContext = ctx;
                    _outputIndex = outIdx;
                    _captureSize = sz;
                    _duplication = dup;
                    break;
                }
                if (dev != null) { try { dev.Dispose(); } catch { } }
                if (ctx != null) { try { ctx.Dispose(); } catch { } }
                try { adapter.Dispose(); } catch { }
            }

            if (_duplication == null)
            {
                ID3D11Device? dev = null;
                ID3D11DeviceContext? ctx = null;
                try
                {
                    D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, null!, out dev, out ctx).CheckError();
                    using var dxgiDev = dev.QueryInterface<IDXGIDevice>();
                    IDXGIAdapter devAdapter = dxgiDev.GetAdapter();
                    try
                    {
                        if (TryAttachToOutput(dev, devAdapter, out int outIdx, out Size sz, out IDXGIOutputDuplication? dup, ref last))
                        {
                            _adapter = devAdapter.QueryInterface<IDXGIAdapter1>();
                            _d3dDevice = dev;
                            _d3dContext = ctx;
                            _outputIndex = outIdx;
                            _captureSize = sz;
                            _duplication = dup;
                            dev = null;
                            ctx = null;
                        }
                    }
                    finally { try { devAdapter.Dispose(); } catch { } }
                }
                catch (Exception ex) { last = ex; }
                finally
                {
                    if (dev != null) { try { dev.Dispose(); } catch { } }
                    if (ctx != null) { try { ctx.Dispose(); } catch { } }
                }
            }

            if (_duplication == null)
                throw new InvalidOperationException("初始化桌面复制失败：" + (last?.Message ?? "未找到可用显示输出"), last);
            if (_captureSize.Width <= 0 || _captureSize.Height <= 0) throw new InvalidOperationException("获取桌面尺寸失败");

            _outSize = _captureSize;
            CreateStaging(_outSize);
        }

        private bool TryAttachToOutput(ID3D11Device device, IDXGIAdapter adapter, out int outIndex, out Size size, out IDXGIOutputDuplication? dup, ref Exception? last)
        {
            outIndex = 0;
            size = Size.Empty;
            dup = null;
            for (int oi = 0; oi < 16; oi++)
            {
                try
                {
                    dup = CreateDuplicationFor(device, adapter, oi, out size);
                    outIndex = oi;
                    return true;
                }
                catch (Exception ex) { last = ex; }
            }
            return false;
        }

        private static IDXGIOutputDuplication CreateDuplicationFor(ID3D11Device device, IDXGIAdapter adapter, int outputIndex, out Size size)
        {
            size = Size.Empty;
            if (adapter.EnumOutputs((uint)outputIndex, out IDXGIOutput output).Failure)
                throw new InvalidOperationException("显示器不可用");
            using (output)
            using (var output1 = output.QueryInterface<IDXGIOutput1>())
            {
                var desc = output1.Description;
                if (!desc.AttachedToDesktop) throw new InvalidOperationException("显示器未连接到桌面");
                size = new Size(
                    desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left,
                    desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top);
                return output1.DuplicateOutput(device);
            }
        }

        private void CreateStaging(Size size)
        {
            int w = size.Width, h = size.Height;
            _frameBuffer = new byte[w * 4 * h];
            var stagingDesc = new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            };
            try
            {
                try { _staging?.Dispose(); } catch { }
                _staging = _d3dDevice!.CreateTexture2D(stagingDesc);
            }
            catch (Exception ex) { throw new InvalidOperationException("创建读回纹理失败：" + ex.Message, ex); }
        }

        private IDXGIOutputDuplication CreateDuplication(out Size size)
        {
            if (_adapter == null || _d3dDevice == null) throw new InvalidOperationException("图形设备未初始化");
            if (_adapter.EnumOutputs((uint)_outputIndex, out IDXGIOutput output).Failure)
                throw new InvalidOperationException("显示器不可用");
            using (output)
            using (var output1 = output.QueryInterface<IDXGIOutput1>())
            {
                var desc = output1.Description;
                size = new Size(
                    desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left,
                    desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top);
                return output1.DuplicateOutput(_d3dDevice);
            }
        }

        private bool TryRecoverDuplication()
        {
            try { _duplication?.Dispose(); } catch { }
            _duplication = null;

            // 锁屏、UAC 提权等会让桌面复制失效，但桌面本身还在：等它恢复后重建即可
            for (int i = 0; i < 150 && isRecording; i++)
            {
                try
                {
                    var dup = CreateDuplication(out Size size);
                    _captureSize = size;
                    _duplication = dup;
                    return true;
                }
                catch
                {
                    Thread.Sleep(100);
                }
            }
            return false;
        }

        private void StartRec()
        {
            if (isRecording) return;
            Directory.CreateDirectory(saveDir);
            _outputBase = Path.Combine(saveDir, $"PolarBear_{DateTime.Now:yyyyMMdd_HHmmss}");
            _outputFile = _outputBase + ".mp4";
            _segmentIndex = 1;
            _captureError = null;
            _lastWriteMs = -1;
            _lastTimestamp = 0;

            try
            {
                HardwareAutoTuner.Analyze();
                try { InitGraphics(); }
                catch (Exception ex) { throw new InvalidOperationException("图形初始化失败：" + ex.Message, ex); }
                StartAudioCapture();

                isRecording = true;
                isPaused = false;
                sw.Restart();
                _segmentStartMs = 0;
                _captureInitDone = new ManualResetEventSlim(false);
                _captureThread = new Thread(CaptureLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
                _captureThread.Start();

                _captureInitDone.Wait(8000);
                string? initErr = _captureError;
                if (initErr != null) throw new InvalidOperationException("编码器初始化失败：" + initErr);
                if (_writer == null) throw new InvalidOperationException("编码器初始化超时");

                uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                uiTimer.Tick += (s, e) => lblTime.Text = sw.Elapsed.ToString(@"hh\:mm\:ss") + (_perfText.Length > 0 ? "   " + _perfText : "");
                uiTimer.Start();

                UpdateUI();
            }
            catch (Exception ex)
            {
                StopRecInternal();
                EndState();
                ToastForm.ShowToast(this, $"启动失败：{ex.Message}");
            }
        }

        private void StartAudioCapture()
        {
            _audioActive = false;
            _audioFailReported = false;
            while (_audioQueue.TryDequeue(out _)) { }
            _audioPending.Clear();
            _audioTimestamp100ns = 0;
            if (!micOn && !sysOn) return;
            try
            {
                var rec = new NaudioRecorder(_audioQueue, micOn, sysOn);
                rec.Start();
                if (!rec.Ready.Wait(1500) || !rec.Active)
                {
                    string why = rec.InitError;
                    if (string.IsNullOrEmpty(why)) why = rec.Ready.IsSet ? "没有可用的音频采集源" : "初始化超时";
                    rec.Dispose();
                    ToastForm.ShowToast(this, "音频初始化失败，本次仅录制画面：" + why);
                    return;
                }
                _audioRecorder = rec;
                _audioActive = true;
            }
            catch (Exception ex)
            {
                ToastForm.ShowToast(this, "音频初始化失败，本次仅录制画面：" + ex.Message);
            }
        }

        private const int AudioBlockBytes = 4096;

        private void StartAudioWriter(Mp4Writer writer)
        {
            StopAudioWriter();
            _audioPending.Clear();
            _audioTimestamp100ns = 0;
            if (!writer.HasAudio)
            {
                while (_audioQueue.TryDequeue(out _)) { }
                return;
            }
            _audioWriting = true;
            _audioThread = new Thread(() => AudioWriterLoop(writer)) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            _audioThread.Start();
        }

        private void StopAudioWriter()
        {
            _audioWriting = false;
            try { _audioSignal.Set(); } catch { }
            var t = _audioThread;
            _audioThread = null;
            if (t != null) { try { t.Join(3000); } catch { } }
        }

        private void AudioWriterLoop(Mp4Writer writer)
        {
            try
            {
                while (_audioWriting)
                {
                    if (_audioQueue.TryDequeue(out var chunk))
                    {
                        if (!isPaused && chunk.Length > 0) _audioPending.AddRange(chunk);
                        FlushAudioBlocks(writer, false);
                        continue;
                    }
                    _audioSignal.WaitOne(5);
                }
                if (!isPaused) FlushAudioBlocks(writer, true);
            }
            catch { }
        }

        private void FlushAudioBlocks(Mp4Writer writer, bool final)
        {
            while (_audioPending.Count >= AudioBlockBytes)
            {
                var block = new byte[AudioBlockBytes];
                _audioPending.CopyTo(0, block, 0, AudioBlockBytes);
                _audioPending.RemoveRange(0, AudioBlockBytes);
                WriteAudioBlock(writer, block);
            }
            if (final && _audioPending.Count > 0)
            {
                while (_audioPending.Count % AudioBlockBytes != 0) _audioPending.Add(0);
                while (_audioPending.Count >= AudioBlockBytes)
                {
                    var block = new byte[AudioBlockBytes];
                    _audioPending.CopyTo(0, block, 0, AudioBlockBytes);
                    _audioPending.RemoveRange(0, AudioBlockBytes);
                    WriteAudioBlock(writer, block);
                }
            }
        }

        private void WriteAudioBlock(Mp4Writer writer, byte[] block)
        {
            if (!writer.HasAudio || isPaused) return;
            int frames = block.Length / 4;
            if (frames <= 0) return;
            long dur = (long)frames * 10_000_000L / AudioSampleRate;
            try
            {
                writer.WriteAudioFrame(block, _audioTimestamp100ns, dur);
                _audioTimestamp100ns += dur;
            }
            catch (Exception ex)
            {
                writer.DisableAudio();
                if (!_audioFailReported)
                {
                    _audioFailReported = true;
                    try { BeginInvoke(new Action(() => ToastForm.ShowToast(this, "音频写入失败，本次改为仅录制画面：" + ex.Message))); } catch { }
                }
            }
        }

        private void CaptureLoop()
        {
            bool initOk = false;
            try
            {
                int w = _outSize.Width, h = _outSize.Height;
                int audioRate = _audioActive ? AudioSampleRate : 0;
                _writer = Mp4Writer.Create(_outputFile, HardwareAutoTuner.Bitrate * 1000, w, h, Math.Max(1, HardwareAutoTuner.Fps), audioRate, HardwareAutoTuner.UseHardware);
                StartAudioWriter(_writer);
                initOk = true;
                _captureInitDone?.Set();
                string? audioWarn = _writer.AudioSetupError;
                if (audioWarn != null)
                {
                    try { BeginInvoke(new Action(() => ToastForm.ShowToast(this, "音频流创建失败，本次仅录制画面：" + audioWarn))); } catch { }
                }
                CaptureLoopCore(_writer);
            }
            catch (Exception ex)
            {
                _captureError = ex.Message;
            }
            finally
            {
                string? finErr = null;
                try
                {
                    StopAudioWriter();
                    var w0 = _writer;
                    if (w0 != null) { w0.Dispose(); finErr = w0.FinalizeError; }
                }
                catch (Exception ex) { finErr = ex.Message; }
                _writer = null;
                _captureInitDone?.Set();
                if (initOk && isRecording)
                {
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            if (!isRecording) return;
                            string? err = _captureError;
                            StopRecInternal();
                            EndState();
                            if (!string.IsNullOrEmpty(err)) ToastForm.ShowToast(this, "录制中断：" + err);
                        }));
                    }
                    catch { }
                }
                else if (!string.IsNullOrEmpty(finErr))
                {
                    try { BeginInvoke(new Action(() => ToastForm.ShowToast(this, "视频收尾失败，文件可能损坏：" + finErr))); } catch { }
                }
            }
        }

        private void CaptureLoopCore(Mp4Writer writer)
        {
            int w = _outSize.Width, h = _outSize.Height;
            int fps = Math.Max(1, HardwareAutoTuner.Fps);
            int targetInterval = Math.Max(1, 1000 / fps);
            int intervalMs = targetInterval;
            int audioRate = _audioActive ? AudioSampleRate : 0;
            int waitMs = audioRate > 0 ? 10 : 100;
            long nextAllowedMs = 0;
            long encAvgMs = -1;
            long capAvgMs = -1;
            int framesWritten = 0;
            long perfLastMs = sw.ElapsedMilliseconds;

            while (isRecording)
            {
                if (isPaused) { Thread.Sleep(10); continue; }

                var r = _duplication!.AcquireNextFrame((uint)waitMs, out _, out var desktopResource);
                if (r.Success)
                {
                    try
                    {
                        long nowMs = sw.ElapsedMilliseconds;
                        if (nowMs >= nextAllowedMs)
                        {
                            using var frameTex = desktopResource.QueryInterface<ID3D11Texture2D>();
                            long ts = Math.Max(0, nowMs - _segmentStartMs) * 10000L;
                            long c0 = sw.ElapsedMilliseconds;
                            _d3dContext!.CopyResource(_staging!, frameTex);
                            ReadStagingToBuffer(w, h);
                            long capMs = sw.ElapsedMilliseconds - c0;
                            capAvgMs = capAvgMs < 0 ? capMs : (capAvgMs * 3 + capMs) / 4;
                            long t0 = sw.ElapsedMilliseconds;
                            writer.WriteFrame(_frameBuffer!, ts, (long)Math.Max(1, intervalMs) * 10000L);
                            long encMs = sw.ElapsedMilliseconds - t0;
                            encAvgMs = encAvgMs < 0 ? encMs : (encAvgMs * 3 + encMs) / 4;
                            intervalMs = (int)Math.Min(1000, Math.Max(targetInterval, encAvgMs + 2));
                            _lastWriteMs = nowMs;
                            _lastTimestamp = ts;
                            nextAllowedMs = nowMs + intervalMs;
                            framesWritten++;
                            if (nowMs - perfLastMs >= 3000)
                            {
                                double sec = (nowMs - perfLastMs) / 1000.0;
                                _perfText = $"{framesWritten / sec:F1}fps cap={capAvgMs}ms enc={encAvgMs}ms";
                                ToastForm.WriteLog($"perf fps={framesWritten / sec:F1} interval={intervalMs}ms cap={capAvgMs}ms enc={encAvgMs}ms audioQ={_audioQueue.Count} audioPending={_audioPending.Count}");
                                framesWritten = 0;
                                perfLastMs = nowMs;
                            }
                        }
                    }
                    finally
                    {
                        desktopResource.Dispose();
                        _duplication!.ReleaseFrame();
                    }
                }
                else
                {
                    int code = unchecked((int)r.Code);
                    if (code == DXGI_ERROR_ACCESS_LOST)
                    {
                        if (!TryRecoverDuplication())
                            throw new InvalidOperationException("显示输出已变化（屏幕被锁定或设备丢失）");
                        if (_captureSize != new Size(w, h))
                        {
                            try { WriteTailSample(writer); } catch { }
                            StopAudioWriter();
                            try { writer.Dispose(); } catch { }
                            _writer = null;
                            _segmentIndex++;
                            _outputFile = _outputBase + "_" + _segmentIndex + ".mp4";
                            _outSize = _captureSize;
                            CreateStaging(_outSize);
                            w = _outSize.Width; h = _outSize.Height;
                            _segmentStartMs = sw.ElapsedMilliseconds;
                            _lastWriteMs = -1;
                            _lastTimestamp = 0;
                            nextAllowedMs = 0;
                            while (_audioQueue.TryDequeue(out _)) { }
                            writer = Mp4Writer.Create(_outputFile, HardwareAutoTuner.Bitrate * 1000, w, h, fps, audioRate, HardwareAutoTuner.UseHardware);
                            _writer = writer;
                            StartAudioWriter(writer);
                        }
                    }
                    else if (code == DXGI_ERROR_WAIT_TIMEOUT)
                    {
                    }
                    else
                    {
                        Thread.Sleep(1);
                    }
                }
            }

            try { WriteTailSample(writer); } catch { }
        }

        private void WriteTailSample(Mp4Writer writer)
        {
            if (_lastWriteMs < 0) return;
            int intervalMs = Math.Max(1, 1000 / Math.Max(1, HardwareAutoTuner.Fps));
            long stopMs = sw.ElapsedMilliseconds;
            if (stopMs - _lastWriteMs <= intervalMs) return;
            long ts = Math.Max(_lastTimestamp + 1, Math.Max(0, stopMs - _segmentStartMs - intervalMs) * 10000L);
            writer.WriteFrame(_frameBuffer!, ts);
        }

        private void ReadStagingToBuffer(int width, int height)
        {
            int rowBytes = width * 4;
            int total = rowBytes * height;
            if (_frameBuffer == null || _frameBuffer.Length != total) _frameBuffer = new byte[total];

            var mapped = _d3dContext!.Map(_staging!, 0, MapMode.Read);
            try
            {
                int pitch = (int)mapped.RowPitch;
                for (int y = 0; y < height; y++)
                {
                    int srcY = height - 1 - y;
                    Marshal.Copy(IntPtr.Add(mapped.DataPointer, srcY * pitch), _frameBuffer, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                _d3dContext!.Unmap(_staging!, 0);
            }
        }

        private void StopRec()
        {
            if (!isRecording) return;
            StopRecInternal();
            EndState();
        }

        private void StopRecInternal()
        {
            isRecording = false;
            _perfText = "";
            try { _audioRecorder?.Dispose(); } catch { }
            _audioRecorder = null;
            _audioActive = false;
            while (_audioQueue.TryDequeue(out _)) { }

            var t = _captureThread;
            if (t != null)
            {
                try
                {
                    long deadline = Environment.TickCount64 + 180000;
                    while (t.IsAlive && Environment.TickCount64 < deadline) t.Join(100);
                    if (t.IsAlive) return;
                }
                catch { }
            }
            _captureThread = null;

            try { _writer?.Dispose(); } catch { }
            _writer = null;
            try { _duplication?.Dispose(); } catch { }
            _duplication = null;
            try { _staging?.Dispose(); } catch { }
            _staging = null;
            try { _d3dContext?.Dispose(); } catch { }
            _d3dContext = null;
            try { _d3dDevice?.Dispose(); } catch { }
            _d3dDevice = null;
            try { _adapter?.Dispose(); } catch { }
            _adapter = null;
            _frameBuffer = null;
            _lastWriteMs = -1;
            _captureError = null;
        }

        private void EndState()
        {
            isRecording = isPaused = false;
            sw.Reset();
            uiTimer?.Stop();
            uiTimer?.Dispose();
            uiTimer = null;
            lblTime.Text = "00:00:00";
            UpdateUI();
        }

        private void PauseRec()
        {
            if (!isRecording || isPaused) return;
            isPaused = true;
            sw.Stop();
            uiTimer?.Stop();
            UpdateUI();
        }

        private void ResumeRec()
        {
            if (!isRecording || !isPaused) return;
            isPaused = false;
            sw.Start();
            uiTimer?.Start();
            UpdateUI();
        }

        private void OpenSettings()
        {
            using (var sf = new SettingsForm(this, saveDir, language, hkStart, hkPause, hkStop, hkToggle))
            {
                if (sf.ShowDialog() == DialogResult.OK)
                {
                    Keys nStart = SanitizeHotkey(sf.HotkeyStart), nPause = SanitizeHotkey(sf.HotkeyPause), nStop = SanitizeHotkey(sf.HotkeyStop), nToggle = SanitizeHotkey(sf.HotkeyToggle);
                    bool hotkeysChanged = hkStart != nStart || hkPause != nPause || hkStop != nStop || hkToggle != nToggle;
                    saveDir = sf.SaveDir; language = sf.Language;
                    hkStart = nStart; hkPause = nPause; hkStop = nStop; hkToggle = nToggle;
                    SaveSettings();
                    ApplyLanguage();
                    if (hotkeysChanged)
                    {
                        var failed = RegisterGlobalHotkeys();
                        if (failed.Count > 0)
                            ToastForm.ShowToast(this, "部分快捷键未生效（被其他程序占用或重复）：" + string.Join("、", failed));
                    }
                }
            }
        }

        private void ApplyLanguage()
        {
            this.Text = L("app_title");
            btnStart.Text = "● " + L("start");
            btnPause.Text = "⏸ " + L("pause");
            btnResume.Text = "▶ " + L("resume");
            btnStop.Text = "■ " + L("stop");
            btnMic.Text = (micOn ? "🎤 " : "🔇 ") + L(micOn ? "mic_on" : "mic_off");
            btnSystemSound.Text = "🖥 " + L(sysOn ? "sys_on" : "sys_off");
            btnSettings.Text = "⚙ " + L("settings");
            AutoLayoutButtons();
        }

        private void AutoLayoutButtons()
        {
            int margin = 14, gap = 8, topBarH = 34, row1Y = topBarH + 8, row2Y = row1Y + 48, btnH = 40;
            RoundedButton[] row1 = { btnStart, btnPause, btnResume, btnStop };
            RoundedButton[] row2 = { btnMic, btnSystemSound, btnSettings };

            int x = margin;
            foreach (var b in row1) { int w = b.GetPreferredWidth() + 10; b.Size = new Size(w, btnH); b.Location = new Point(x, row1Y); x += w + gap; }
            int row1End = x - gap + margin;

            x = margin;
            foreach (var b in row2) { int w = b.GetPreferredWidth() + 10; b.Size = new Size(w, btnH); b.Location = new Point(x, row2Y); x += w + gap; }
            int row2End = x - gap + margin;

            int winW = Math.Max(Math.Max(row1End, row2End), 340);
            int winH = row2Y + btnH + margin;
            this.ClientSize = new Size(winW, winH);

            lblTime.Location = new Point((winW - lblTime.Width) / 2, 8);
            btnMin.Size = new Size(30, 24); btnMin.Location = new Point(winW - 76, 6);
            btnClose.Size = new Size(30, 24); btnClose.Location = new Point(winW - 42, 6);
            this.Invalidate();
        }
    }

    // ================= Media Foundation 原生 COM 封装 =================
    // 注意：vtable 槽位顺序必须和 mfobjects.h 完全一致：
    //   IMFAttributes 30 个方法 → IMFMediaType / IMFSample 自己的方法排在其后（COM 接口继承，基接口槽位在最前）

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] int Compare([MarshalAs(UnmanagedType.Interface)] IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems([MarshalAs(UnmanagedType.Interface)] IMFAttributes pDest);
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSample
    {
        [PreserveSig] int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] int Compare([MarshalAs(UnmanagedType.Interface)] IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems([MarshalAs(UnmanagedType.Interface)] IMFAttributes pDest);
        [PreserveSig] int GetSampleFlags(out uint dwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long hnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long hnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer([MarshalAs(UnmanagedType.Interface)] IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer([MarshalAs(UnmanagedType.Interface)] IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFMediaType
    {
        [PreserveSig] int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] int Compare([MarshalAs(UnmanagedType.Interface)] IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems([MarshalAs(UnmanagedType.Interface)] IMFAttributes pDest);
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
        [PreserveSig] int IsEqual([MarshalAs(UnmanagedType.Interface)] IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSinkWriter
    {
        [PreserveSig] int AddStream([MarshalAs(UnmanagedType.Interface)] IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(uint dwStreamIndex, [MarshalAs(UnmanagedType.Interface)] IMFMediaType pInputMediaType, IntPtr pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint dwStreamIndex, [MarshalAs(UnmanagedType.Interface)] IMFSample pSample);
        [PreserveSig] int SendStreamTick(uint dwStreamIndex, long llTimestamp);
        [PreserveSig] int PlaceMarker(uint dwStreamIndex, IntPtr pvContext);
        [PreserveSig] int NotifyEndOfStream(uint dwStreamIndex);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int Finalize();
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, in Guid guidService, in Guid riid, out IntPtr ppvObject);
        [PreserveSig] int GetStatistics(uint dwStreamIndex, IntPtr pStats);
    }

    internal static class MFNative
    {
        [DllImport("mfplat.dll", ExactSpelling = true)] internal static extern int MFStartup(uint version, uint flags);
        [DllImport("mfplat.dll", ExactSpelling = true)] internal static extern int MFShutdown();
        [DllImport("mfplat.dll", ExactSpelling = true)] internal static extern int MFCreateMediaType(out IMFMediaType ppMFType);
        [DllImport("mfplat.dll", ExactSpelling = true)] internal static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);
        [DllImport("mfplat.dll", ExactSpelling = true)] internal static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);
        [DllImport("mfplat.dll", ExactSpelling = true)] internal static extern int MFCreateSample(out IMFSample ppIMFSample);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int MFCreateSinkWriterFromURL([MarshalAs(UnmanagedType.LPWStr)] string pwszOutputURL, IntPtr pByteStream, IMFAttributes? pAttributes, out IMFSinkWriter ppSinkWriter);

        internal static void Check(int hr)
        {
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        }
    }

    internal sealed class Mp4Writer : IDisposable
    {
        private readonly IMFSinkWriter _sink;
        private readonly uint _streamIndex;
        private readonly uint _audioStream;
        private readonly long _frameDuration;
        private readonly object _writeLock = new object();
        private bool _disposed;

        private volatile bool _audioEnabled;
        public bool HasAudio => _audioStream != uint.MaxValue && _audioEnabled;
        public string? AudioSetupError { get; private set; }
        public string? FinalizeError { get; private set; }
        public void DisableAudio() { _audioEnabled = false; }

        private static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MF_MT_AVG_BITRATE = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        private static readonly Guid MF_MT_INTERLACE_MODE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        private static readonly Guid MF_MT_FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_FRAME_RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        private static readonly Guid MF_MT_AUDIO_CHANNEL_MASK = new Guid("55fb5765-644a-4caf-8479-938983bb1588");
        private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new Guid("1aab75c8-cfef-451c-ab95-ac034b8e1731");
        private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new Guid("322de230-9eeb-43bd-ab7a-ff412251541d");
        private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
        private static readonly Guid MFMediaType_Video = new Guid("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_H264 = new Guid("34363248-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_RGB32 = new Guid("00000016-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFMediaType_Audio = new Guid("73647561-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFAudioFormat_AAC = new Guid("00001610-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFAudioFormat_PCM = new Guid("00000001-0000-0010-8000-00AA00389B71");
        private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new Guid("a634a91c-822b-41b9-a494-4de4643612b0");

        private Mp4Writer(IMFSinkWriter sink, uint streamIndex, long frameDuration, uint audioStream)
        {
            _sink = sink;
            _streamIndex = streamIndex;
            _frameDuration = frameDuration;
            _audioStream = audioStream;
            _audioEnabled = audioStream != uint.MaxValue;
        }

        private static void Chk(int hr, string stage)
        {
            if (hr < 0)
            {
                var ex = Marshal.GetExceptionForHR(hr);
                string m = ex != null ? ex.Message : ("0x" + hr.ToString("X8"));
                throw new InvalidOperationException(stage + "：" + m);
            }
        }

        public static Mp4Writer Create(string file, int bitrate, int width, int height, int fps, int audioSampleRate = 0, bool useHardware = false)
        {
            MFNative.Check(MFNative.MFStartup(0x00020070, 0));
            try { return CreateInternal(file, bitrate, width, height, fps, audioSampleRate, useHardware); }
            catch { try { MFNative.MFShutdown(); } catch { } throw; }
        }

        private static Mp4Writer CreateInternal(string file, int bitrate, int width, int height, int fps, int audioSampleRate, bool useHardware)
        {
            IMFSinkWriter? sink = null;
            IMFMediaType? outType = null;
            IMFMediaType? inType = null;
            IMFAttributes? attrs = null;
            try
            {
                int openHr;
                if (useHardware)
                {
                    try
                    {
                        if (MFNative.MFCreateAttributes(out attrs, 1) >= 0 && attrs != null)
                        {
                            attrs.SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
                            openHr = MFNative.MFCreateSinkWriterFromURL(file, IntPtr.Zero, attrs, out sink);
                            if (openHr < 0) { sink = null; openHr = MFNative.MFCreateSinkWriterFromURL(file, IntPtr.Zero, null, out sink); }
                        }
                        else openHr = MFNative.MFCreateSinkWriterFromURL(file, IntPtr.Zero, null, out sink);
                    }
                    catch { openHr = MFNative.MFCreateSinkWriterFromURL(file, IntPtr.Zero, null, out sink); }
                }
                else openHr = MFNative.MFCreateSinkWriterFromURL(file, IntPtr.Zero, null, out sink);
                Chk(openHr, "MFCreateSinkWriterFromURL");
                Chk(MFNative.MFCreateMediaType(out outType), "MFCreateMediaType(输出)");
                Chk(outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video), "SetGUID(输出 主类型)");
                Chk(outType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264), "SetGUID(输出 子类型)");
                Chk(outType.SetUINT32(MF_MT_AVG_BITRATE, (uint)bitrate), "SetUINT32(码率)");
                Chk(outType.SetUINT32(MF_MT_INTERLACE_MODE, 2), "SetUINT32(输出 隔行)");
                Chk(outType.SetUINT64(MF_MT_FRAME_SIZE, ((ulong)(uint)width << 32) | (uint)height), "SetUINT64(输出 尺寸)");
                Chk(outType.SetUINT64(MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1UL), "SetUINT64(输出 帧率)");
                Chk(sink.AddStream(outType, out uint streamIndex), "AddStream");

                Chk(MFNative.MFCreateMediaType(out inType), "MFCreateMediaType(输入)");
                Chk(inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video), "SetGUID(输入 主类型)");
                Chk(inType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32), "SetGUID(输入 子类型)");
                Chk(inType.SetUINT32(MF_MT_INTERLACE_MODE, 2), "SetUINT32(输入 隔行)");
                Chk(inType.SetUINT64(MF_MT_FRAME_SIZE, ((ulong)(uint)width << 32) | (uint)height), "SetUINT64(输入 尺寸)");
                Chk(inType.SetUINT64(MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1UL), "SetUINT64(输入 帧率)");
                Chk(sink.SetInputMediaType(streamIndex, inType, IntPtr.Zero), "SetInputMediaType");

                uint audioStream = uint.MaxValue;
                string? audioErr = null;
                if (audioSampleRate > 0)
                {
                    try { audioStream = AddAudio(sink, audioSampleRate, out audioErr); }
                    catch { throw; }
                }

                Chk(sink.BeginWriting(), "BeginWriting");

                var writer = new Mp4Writer(sink, streamIndex, 10_000_000L / Math.Max(1, fps), audioStream) { AudioSetupError = audioErr };
                sink = null;
                return writer;
            }
            finally
            {
                if (attrs != null) { try { Marshal.ReleaseComObject(attrs); } catch { } }
                if (sink != null) { try { Marshal.ReleaseComObject(sink); } catch { } }
                if (outType != null) { try { Marshal.ReleaseComObject(outType); } catch { } }
                if (inType != null) { try { Marshal.ReleaseComObject(inType); } catch { } }
            }
        }

        private static uint AddAudio(IMFSinkWriter sink, int sampleRate, out string? softError)
        {
            softError = null;
            IMFMediaType? outType = null;
            IMFMediaType? inType = null;
            bool streamAdded = false;
            try
            {
                const int channels = 2, bits = 16, blockAlign = 4;
                Chk(MFNative.MFCreateMediaType(out outType), "MFCreateMediaType(音频输出)");
                Chk(outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio), "SetGUID(音频输出 主类型)");
                Chk(outType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC), "SetGUID(音频输出 子类型)");
                Chk(outType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, bits), "SetUINT32(音频 位深)");
                Chk(outType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)sampleRate), "SetUINT32(音频 采样率)");
                Chk(outType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, channels), "SetUINT32(音频 声道)");
                Chk(outType.SetUINT32(MF_MT_AUDIO_CHANNEL_MASK, 3), "SetUINT32(音频 声道掩码)");
                Chk(outType.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 16000), "SetUINT32(音频 码率)");
                int addHr = sink.AddStream(outType, out uint audioIndex);
                if (addHr < 0)
                {
                    var ex0 = Marshal.GetExceptionForHR(addHr);
                    softError = "AddStream(音频)：" + (ex0 != null ? ex0.Message : "0x" + addHr.ToString("X8"));
                    return uint.MaxValue;
                }
                streamAdded = true;

                Chk(MFNative.MFCreateMediaType(out inType), "MFCreateMediaType(音频输入)");
                Chk(inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio), "SetGUID(音频输入 主类型)");
                Chk(inType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM), "SetGUID(音频输入 子类型)");
                Chk(inType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, bits), "SetUINT32(音频输入 位深)");
                Chk(inType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)sampleRate), "SetUINT32(音频输入 采样率)");
                Chk(inType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, channels), "SetUINT32(音频输入 声道)");
                Chk(inType.SetUINT32(MF_MT_AUDIO_CHANNEL_MASK, 3), "SetUINT32(音频输入 声道掩码)");
                Chk(inType.SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, blockAlign), "SetUINT32(音频输入 块对齐)");
                Chk(inType.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)(sampleRate * blockAlign)), "SetUINT32(音频输入 字节率)");
                Chk(sink.SetInputMediaType(audioIndex, inType, IntPtr.Zero), "SetInputMediaType(音频)");
                return audioIndex;
            }
            catch (Exception)
            {
                if (!streamAdded) { softError = "音频流准备失败"; return uint.MaxValue; }
                throw;
            }
            finally
            {
                if (outType != null) { try { Marshal.ReleaseComObject(outType); } catch { } }
                if (inType != null) { try { Marshal.ReleaseComObject(inType); } catch { } }
            }
        }

        public void WriteFrame(byte[] frame, long timestamp100ns, long duration100ns = 0)
        {
            WriteSampleInternal(_streamIndex, frame, timestamp100ns, duration100ns > 0 ? duration100ns : _frameDuration);
        }

        public void WriteAudioFrame(byte[] pcm, long timestamp100ns, long duration100ns)
        {
            if (!HasAudio || pcm.Length == 0 || duration100ns <= 0) return;
            WriteSampleInternal(_audioStream, pcm, timestamp100ns, duration100ns);
        }

        private void WriteSampleInternal(uint stream, byte[] data, long timestamp100ns, long duration100ns)
        {
            IMFMediaBuffer? buffer = null;
            IMFSample? sample = null;
            try
            {
                Chk(MFNative.MFCreateMemoryBuffer((uint)data.Length, out buffer), "MFCreateMemoryBuffer");
                Chk(buffer.Lock(out IntPtr ptr, out _, out _), "Lock");
                try { Marshal.Copy(data, 0, ptr, data.Length); }
                finally { buffer.Unlock(); }
                Chk(buffer.SetCurrentLength((uint)data.Length), "SetCurrentLength");
                Chk(MFNative.MFCreateSample(out sample), "MFCreateSample");
                Chk(sample.AddBuffer(buffer), "AddBuffer");
                Chk(sample.SetSampleTime(timestamp100ns), "SetSampleTime");
                Chk(sample.SetSampleDuration(duration100ns), "SetSampleDuration");
                lock (_writeLock) { Chk(_sink.WriteSample(stream, sample), "WriteSample"); }
            }
            finally
            {
                if (sample != null) { try { Marshal.ReleaseComObject(sample); } catch { } }
                if (buffer != null) { try { Marshal.ReleaseComObject(buffer); } catch { } }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                int hr = _sink.Finalize();
                if (hr < 0)
                {
                    var ex = Marshal.GetExceptionForHR(hr);
                    FinalizeError = ex != null ? ex.Message : ("0x" + hr.ToString("X8"));
                }
            }
            catch (Exception ex) { FinalizeError = ex.Message; }
            try { Marshal.ReleaseComObject(_sink); } catch { }
            try { MFNative.MFShutdown(); } catch { }
        }
    }

    internal static class AudioDsp
    {
        public static byte[] Mix(byte[] a, byte[] b)
        {
            int len = Math.Max(a.Length, b.Length);
            var res = new byte[len];
            for (int i = 0; i + 1 < len; i += 2)
            {
                int va = i + 1 < a.Length ? (short)(a[i] | (a[i + 1] << 8)) : 0;
                int vb = i + 1 < b.Length ? (short)(b[i] | (b[i + 1] << 8)) : 0;
                int v = va + vb;
                if (v > 32767) v = 32767;
                else if (v < -32768) v = -32768;
                res[i] = (byte)(v & 0xFF);
                res[i + 1] = (byte)((v >> 8) & 0xFF);
            }
            return res;
        }
    }

    internal sealed class StereoPickProvider : ISampleProvider
    {
        private readonly ISampleProvider _src;
        private readonly int _ch;

        public StereoPickProvider(ISampleProvider src)
        {
            _src = src;
            _ch = src.WaveFormat.Channels;
        }

        public WaveFormat WaveFormat => WaveFormat.CreateIeeeFloatWaveFormat(_src.WaveFormat.SampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int framesWanted = count / 2;
            if (framesWanted <= 0) return 0;
            var tmp = new float[framesWanted * _ch];
            int read = _src.Read(tmp, 0, tmp.Length);
            int frames = read / _ch;
            for (int f = 0; f < frames; f++)
            {
                buffer[offset + f * 2] = tmp[f * _ch];
                buffer[offset + f * 2 + 1] = _ch > 1 ? tmp[f * _ch + 1] : tmp[f * _ch];
            }
            return frames * 2;
        }
    }

    internal sealed class Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;

        public static Biquad Notch(double freq, double q, double fs)
        {
            double w0 = 2.0 * Math.PI * freq / fs;
            double alpha = Math.Sin(w0) / (2.0 * q);
            double a0 = 1.0 + alpha;
            var f = new Biquad();
            f._b0 = 1.0 / a0;
            f._b1 = -2.0 * Math.Cos(w0) / a0;
            f._b2 = 1.0 / a0;
            f._a1 = -2.0 * Math.Cos(w0) / a0;
            f._a2 = (1.0 - alpha) / a0;
            return f;
        }

        public double Process(double x)
        {
            double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x;
            _y2 = _y1; _y1 = y;
            return y;
        }

        public Biquad Clone()
        {
            return new Biquad { _b0 = _b0, _b1 = _b1, _b2 = _b2, _a1 = _a1, _a2 = _a2 };
        }
    }

    internal sealed class CaptureChain : IDisposable
    {
        private readonly IWaveIn _in;
        private readonly ISampleProvider _prov;
        private readonly bool _mic;
        private readonly BufferedWaveProvider? _buffered;
        public string FormatDesc = "";
        public int Underruns;
        public double LastRms;
        private readonly float[] _buf = new float[9600 * 2];
        private readonly List<Biquad> _fL = new List<Biquad>();
        private readonly List<Biquad> _fR = new List<Biquad>();
        private double _hpLx, _hpLy, _hpRx, _hpRy;
        private const double HpCoef = 0.9896;
        private const double MicGain = 1.7;
        private const int GateHoldFrames = 1920;
        private const double GateAttack = 0.10;
        private const double GateRelease = 0.10;
        private double _floor = 0.020;
        private bool _gateOpen;
        private int _gateHold;
        private int _gateArms;
        private double _gateEnv = 1.0;

        public static CaptureChain CreateLoopback()
        {
            return new CaptureChain(new WasapiLoopbackCapture(), false);
        }

        public static CaptureChain CreateMic()
        {
            return new CaptureChain(new WasapiCapture(), true);
        }

        private CaptureChain(IWaveIn cap, bool mic)
        {
            _in = cap;
            _mic = mic;
            if (mic)
            {
                double[] freqs = { 50, 60, 100, 120, 150, 180, 200, 240, 250, 300, 350, 360, 400, 420, 450, 480, 500, 540, 550, 600, 650, 660, 700, 720, 750, 780, 800, 840, 850, 900, 950, 960, 1000, 1020, 1050, 1080, 1100, 1140, 1150, 1200, 1250, 1260, 1300, 1320, 1350, 1380, 1400, 1440, 1450, 1500, 1550, 1560, 1600, 1620, 1650, 1680, 1700, 1740, 1750, 1800, 1850, 1860, 1900, 1920, 1950, 1980, 2000, 2040, 2050, 2100, 2150, 2160, 2200, 2220, 2250, 2280, 2300, 2340, 2350, 2400, 2450, 2460, 2500, 2520, 2550, 2580, 2600, 2640, 2650, 2700, 2750, 2760, 2800, 2820, 2850, 2880, 2900, 2940, 2950, 3000, 3050, 3060, 3100, 3120, 3150, 3180, 3200, 3240, 3250, 3300, 3350, 3360, 3400, 3420, 3450, 3480, 3500, 3540, 3550, 3600, 3650, 3660, 3700, 3720, 3750, 3780, 3800, 3840, 3850, 3900, 3950, 3960, 4000 };
                foreach (double fq in freqs)
                {
                    _fL.Add(Biquad.Notch(fq, 18.0, 48000.0));
                    _fR.Add(_fL[_fL.Count - 1].Clone());
                }
            }
            var buffered = new BufferedWaveProvider(cap.WaveFormat)
            {
                BufferDuration = TimeSpan.FromSeconds(2),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            _buffered = buffered;
            cap.DataAvailable += (s, e) =>
            {
                try { if (e.BytesRecorded > 0) buffered.AddSamples(e.Buffer, 0, e.BytesRecorded); } catch { }
            };
            ISampleProvider sp = buffered.ToSampleProvider();
            if (sp.WaveFormat.Channels != 2) sp = new StereoPickProvider(sp);
            if (sp.WaveFormat.SampleRate != 48000) sp = new WdlResamplingSampleProvider(sp, 48000);
            _prov = sp;
            FormatDesc = $"{cap.WaveFormat.Encoding} {cap.WaveFormat.Channels}ch {cap.WaveFormat.SampleRate}Hz {cap.WaveFormat.BitsPerSample}bit -> {sp.WaveFormat.Channels}ch {sp.WaveFormat.SampleRate}Hz";
            cap.StartRecording();
        }

        public string BufferLevel => _buffered != null ? $"{_buffered.BufferedDuration.TotalMilliseconds:F0}ms" : "?";

        public byte[] ReadFrames(int frames)
        {
            int got = _prov.Read(_buf, 0, frames * 2);
            if (got < frames * 2) Underruns++;
            int f = Math.Min(frames, Math.Max(0, got) / 2);
            var bytes = new byte[frames * 4];
            double sum = 0;
            int n = 0;
            for (int i = 0; i < f; i++)
            {
                double dl = _buf[i * 2];
                double dr = _buf[i * 2 + 1];
                if (_mic)
                {
                    double yl = HpCoef * (_hpLy + dl - _hpLx); _hpLx = dl; _hpLy = yl;
                    double yr = HpCoef * (_hpRy + dr - _hpRx); _hpRx = dr; _hpRy = yr;
                    dl = yl; dr = yr;
                    for (int k = 0; k < _fL.Count; k++)
                    {
                        dl = _fL[k].Process(dl);
                        dr = _fR[k].Process(dr);
                    }
                }
                _buf[i * 2] = (float)dl;
                _buf[i * 2 + 1] = (float)dr;
                sum += dl * dl + dr * dr;
                n += 2;
            }
            LastRms = n > 0 ? Math.Sqrt(sum / n) : 0;
            if (_mic)
            {
                double rms = LastRms;
                if (rms < _floor) _floor = rms;
                else _floor += (rms - _floor) * 0.003;
                double openThresh = Math.Max(_floor * 2.5, 0.020);
                double closeThresh = Math.Max(_floor * 1.4, 0.010);
                if (!_gateOpen)
                {
                    if (rms > openThresh)
                    {
                        if (++_gateArms >= 3) { _gateOpen = true; _gateHold = GateHoldFrames; }
                    }
                    else _gateArms = 0;
                }
                else
                {
                    if (rms > closeThresh) _gateHold = GateHoldFrames;
                    else if (--_gateHold <= 0) { _gateOpen = false; _gateArms = 0; }
                }
                double target = _gateOpen ? 1.0 : 0.0;
                _gateEnv += (target - _gateEnv) * (_gateOpen ? GateAttack : GateRelease);
                if (!_gateOpen && _gateEnv < 0.02) _gateEnv = 0.0;
                double g = MicGain * _gateEnv;
                for (int i = 0; i < f; i++)
                {
                    double dl = _buf[i * 2] * g;
                    double dr = _buf[i * 2 + 1] * g;
                    short l = ToS16((float)dl);
                    short r = ToS16((float)dr);
                    bytes[i * 4] = (byte)(l & 0xFF);
                    bytes[i * 4 + 1] = (byte)((l >> 8) & 0xFF);
                    bytes[i * 4 + 2] = (byte)(r & 0xFF);
                    bytes[i * 4 + 3] = (byte)((r >> 8) & 0xFF);
                }
            }
            else
            {
                for (int i = 0; i < f; i++)
                {
                    short l = ToS16(_buf[i * 2]);
                    short r = ToS16(_buf[i * 2 + 1]);
                    bytes[i * 4] = (byte)(l & 0xFF);
                    bytes[i * 4 + 1] = (byte)((l >> 8) & 0xFF);
                    bytes[i * 4 + 2] = (byte)(r & 0xFF);
                    bytes[i * 4 + 3] = (byte)((r >> 8) & 0xFF);
                }
            }
            return bytes;
        }

        private static short ToS16(float v)
        {
            if (float.IsNaN(v)) return 0;
            float x = v * 32767f;
            if (x > 32767f) x = 32767f;
            else if (x < -32768f) x = -32768f;
            return (short)x;
        }

        public void Dispose()
        {
            try { _in.StopRecording(); } catch { }
            try { _in.Dispose(); } catch { }
        }
    }

    internal sealed class NaudioRecorder : IDisposable
    {
        private readonly ConcurrentQueue<byte[]> _queue;
        private readonly bool _mic;
        private readonly bool _sys;
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
        private Thread? _thread;
        private volatile bool _running;
        private volatile bool _active;
        private volatile string _initError = "";

        public ManualResetEventSlim Ready => _ready;
        public bool Active => _active;
        public string InitError => _initError;

        public NaudioRecorder(ConcurrentQueue<byte[]> queue, bool mic, bool sys)
        {
            _queue = queue;
            _mic = mic;
            _sys = sys;
        }

        public void Start()
        {
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.Normal };
            try { _thread.SetApartmentState(ApartmentState.MTA); } catch { }
            _thread.Start();
        }

        private void Loop()
        {
            var chains = new List<CaptureChain>();
            var errs = new List<string>();
            try
            {
                if (_sys)
                {
                    try { chains.Add(CaptureChain.CreateLoopback()); }
                    catch (Exception ex) { errs.Add("系统声：" + ex.Message); }
                }
                if (_mic)
                {
                    try { chains.Add(CaptureChain.CreateMic()); }
                    catch (Exception ex) { errs.Add("麦克风：" + ex.Message); }
                }
                _active = chains.Count > 0;
            }
            catch (Exception ex) { errs.Add(ex.Message); _active = false; }
            _initError = string.Join("；", errs);
            _ready.Set();
            try
            {
                Thread.Sleep(200);
                foreach (var c in chains)
                {
                    ToastForm.WriteLog($"audio chain: {c.FormatDesc}");
                }
                var clock = Stopwatch.StartNew();
                long produced = 0;
                long diagMs = 0;
                while (_running && chains.Count > 0)
                {
                    long target = clock.ElapsedMilliseconds * 48L;
                    while (_running && produced < target && chains.Count > 0)
                    {
                        int want = (int)Math.Min(480, target - produced);
                        if (want <= 0) break;
                        byte[]? mixed = null;
                        for (int i = 0; i < chains.Count; i++)
                        {
                            var part = chains[i].ReadFrames(want);
                            mixed = mixed == null ? part : AudioDsp.Mix(mixed, part);
                        }
                        if (mixed != null)
                        {
                            _queue.Enqueue(mixed);
                            produced += want;
                        }
                    }
                    if (clock.ElapsedMilliseconds - diagMs >= 3000)
                    {
                        diagMs = clock.ElapsedMilliseconds;
                        var sb = new List<string>();
                        foreach (var c in chains) sb.Add($"{c.FormatDesc.Split(' ')[0]} buf={c.BufferLevel} under={c.Underruns} rms={c.LastRms:F3}");
                        ToastForm.WriteLog("audio: " + string.Join(" | ", sb));
                    }
                    Thread.Sleep(2);
                }
            }
            catch { }
            finally
            {
                foreach (var c in chains) { try { c.Dispose(); } catch { } }
                _active = false;
            }
        }

        public void Dispose()
        {
            _running = false;
            var t = _thread;
            if (t != null) { try { t.Join(2000); } catch { } }
            _thread = null;
        }
    }

    public static class RoundRectHelper
    {
        public static GraphicsPath Get(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    public class RoundedButton : Button
    {
        public Color Accent { get; set; } = Color.FromArgb(70, 74, 82);
        private float animT = 0f;
        private System.Windows.Forms.Timer? _t;
        private float _target = 0f;

        public RoundedButton()
        {
            FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
            BackColor = Color.Transparent; ForeColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            MouseEnter += (s, e) => StartAnim(1f);
            MouseLeave += (s, e) => StartAnim(0f);
        }

        private void StartAnim(float target)
        {
            _target = target;
            if (_t == null)
            {
                _t = new System.Windows.Forms.Timer { Interval = 30 };
                _t.Tick += (s, e) =>
                {
                    float diff = _target - animT;
                    if (Math.Abs(diff) < 0.05f) { animT = _target; _t.Stop(); }
                    else animT += diff * 0.3f;
                    Invalidate();
                };
            }
            if (!_t.Enabled) _t.Start();
        }

        public int GetPreferredWidth() => Math.Max(TextRenderer.MeasureText(Text, Font).Width + 24, 72);

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var bg = new SolidBrush(Parent != null ? Parent.BackColor : Color.FromArgb(24, 26, 30)))
                g.FillRectangle(bg, ClientRectangle);

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = RoundRectHelper.Get(rect, 10))
            {
                Color c = Accent;
                if (!Enabled) c = Color.FromArgb(50, 52, 56);
                else if (animT > 0) c = Lerp(c, Lighten(c, 30), animT);
                using (var b = new SolidBrush(c)) g.FillPath(b, path);
            }
            Font f = Font;
            if (TextRenderer.MeasureText(Text, f).Width > Width - 10)
                f = new Font(Font.FontFamily, Math.Max(6.5f, Font.Size - 1f), FontStyle.Bold);
            TextRenderer.DrawText(g, Text, f, rect, ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (f != Font) f.Dispose();
        }

        private Color Lighten(Color c, int a) => Color.FromArgb(Math.Min(255, c.R + a), Math.Min(255, c.G + a), Math.Min(255, c.B + a));
        private Color Lerp(Color a, Color b, float t) => Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    public class FlatTabButton : Button
    {
        public bool Active { get; set; }
        public FlatTabButton()
        {
            FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
            BackColor = Color.Transparent; ForeColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9F);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var bg = new SolidBrush(Parent != null ? Parent.BackColor : Color.FromArgb(24, 26, 30))) g.FillRectangle(bg, ClientRectangle);
            using (var path = RoundRectHelper.Get(new Rectangle(0, 0, Width - 1, Height - 1), 8))
            {
                var c = Active ? Color.FromArgb(56, 139, 253) : Color.FromArgb(45, 48, 56);
                using (var b = new SolidBrush(c)) g.FillPath(b, path);
            }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (Active)
            {
                using (var pen = new Pen(Color.FromArgb(180, 220, 255), 2.5f))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, 14, Height - 3, Width - 14, Height - 3);
                }
            }
        }
    }

    public class ToastForm : Form
    {
        private System.Windows.Forms.Timer closeTimer = new System.Windows.Forms.Timer();
        public ToastForm(string msg)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Form1.CustomConfig.ThemeBg;
            ForeColor = Color.White;
            ShowInTaskbar = false;

            var font = new Font("Microsoft YaHei UI", 9.5F);
            int maxTextW = Math.Min(520, Math.Max(280, Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea.Width - 160 : 520));
            Size measured = TextRenderer.MeasureText(msg, font, new Size(maxTextW, 4000),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
            int w = Math.Max(300, Math.Min(maxTextW + 40, measured.Width + 44));
            int h = Math.Max(74, measured.Height + 34);
            Size = new Size(w, h);
            Padding = new Padding(14, 8, 14, 8);

            var lbl = new Label { Text = msg, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.White, Font = font, BackColor = Color.Transparent };
            Controls.Add(lbl);
            closeTimer.Interval = Math.Min(9000, Math.Max(2500, 1400 + msg.Length * 45));
            closeTimer.Tick += (s, e) => { closeTimer.Stop(); if (!IsDisposed) Close(); };
            closeTimer.Start();
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000020 | 0x00000080;
                return cp;
            }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = RoundRectHelper.Get(new Rectangle(0, 0, Width - 1, Height - 1), 12))
            {
                using (var bg = new SolidBrush(Form1.CustomConfig.ThemeBg)) e.Graphics.FillPath(bg, path);
                using (var pen = new Pen(Form1.CustomConfig.PanelBorder, 1.2f)) e.Graphics.DrawPath(pen, path);
            }
        }
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            var old = this.Region;
            using (var path = RoundRectHelper.Get(new Rectangle(0, 0, Width, Height), 12))
                this.Region = new Region(path);
            old?.Dispose();
        }
        public static void WriteLog(string msg)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PolarBearRecording");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "polarbear.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}", Encoding.UTF8);
            }
            catch { }
        }
        public static void ShowToast(IWin32Window owner, string msg)
        {
            WriteLog(msg);
            try
            {
                var t = new ToastForm(msg);
                var f = owner as Form;
                if (f != null && !f.IsDisposed && f.IsHandleCreated)
                {
                    t.StartPosition = FormStartPosition.Manual;
                    t.Show(f);
                    t.Location = new Point(f.Left + Math.Max(0, (f.Width - t.Width) / 2), f.Top + Math.Max(0, (f.Height - t.Height) / 2));
                }
                else t.Show();
            }
            catch { }
        }
    }

    public class SettingsForm : Form
    {
        public string SaveDir { get; private set; }
        public string Language { get; private set; }
        public Keys HotkeyStart { get; private set; }
        public Keys HotkeyPause { get; private set; }
        public Keys HotkeyStop { get; private set; }
        public Keys HotkeyToggle { get; private set; }

        private Panel pageHost;
        private FlatTabButton tabGeneral, tabHotkeys, tabRecord, btnClose;
        private ComboBox cmbLang;
        private TextBox txtPath;
        private HotkeyTextBox[] hkBoxes;
        private Label lblTitle, lblLang, lblPath;
        private Label[] hkLabels;
        private RoundedButton btnBrowse, btnOk;
        private Form1 owner;

        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, ref Form1.RECT lParam);
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();

        public SettingsForm(Form1 o, string saveDir, string language, Keys hkStart, Keys hkPause, Keys hkStop, Keys hkToggle)
        {
            owner = o; SaveDir = saveDir; Language = language;
            HotkeyStart = hkStart; HotkeyPause = hkPause; HotkeyStop = hkStop; HotkeyToggle = hkToggle;

            Text = o.L("settings");
            ClientSize = new Size(620, 390);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.None;
            BackColor = Form1.CustomConfig.ThemeBg;
            ForeColor = Form1.CustomConfig.ThemeFg;
            Font = new Font("Microsoft YaHei UI", 9.5F);
            DoubleBuffered = true;

            this.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    Form1.RECT r = default;
                    SendMessage(this.Handle, 0xA1, 0x2, ref r);
                }
            };

            lblTitle = new Label { Text = o.L("settings"), Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold), ForeColor = Color.White, BackColor = Color.Transparent, AutoSize = true, Location = new Point(16, 10) };

            Font uiFont = this.Font;
            Font btnFont = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            string[] hkTexts = { o.L("hk_start"), o.L("hk_pause"), o.L("hk_stop"), o.L("hk_toggle") };
            int hkLabelMax = 0;
            foreach (var t in hkTexts) hkLabelMax = Math.Max(hkLabelMax, TextRenderer.MeasureText(t + "：", uiFont).Width);
            int langLabelW = TextRenderer.MeasureText(o.L("language") + "：", uiFont).Width;
            int pathLabelW = TextRenderer.MeasureText(o.L("path") + "：", uiFont).Width;
            int browseW = Math.Max(78, TextRenderer.MeasureText(o.L("browse"), btnFont).Width + 26);
            int saveW = Math.Max(120, TextRenderer.MeasureText(o.L("save"), btnFont).Width + 30);

            int generalNeed = 20 + langLabelW + 8 + 240 + 20;
            int hotkeysNeed = 20 + hkLabelMax + 10 + 260 + 20;
            int recordNeed = 20 + pathLabelW + 8 + 80 + 8 + browseW + 20;
            int pageW = Math.Max(588, Math.Max(generalNeed, Math.Max(hotkeysNeed, recordNeed)));
            int formW = Math.Max(620, pageW + 32);
            ClientSize = new Size(formW, 390);

            Controls.Add(lblTitle);

            btnClose = new FlatTabButton { Text = "✕", Size = new Size(32, 26), Location = new Point(formW - 42, 6) };
            btnClose.Click += (s, e) => this.Close();
            Controls.Add(btnClose);

            tabGeneral = new FlatTabButton { Text = o.L("general"), Active = true };
            tabHotkeys = new FlatTabButton { Text = o.L("hotkeys") };
            tabRecord = new FlatTabButton { Text = o.L("record") };
            int tabX = 16;
            foreach (var tb in new[] { tabGeneral, tabHotkeys, tabRecord })
            {
                int tw = Math.Max(84, TextRenderer.MeasureText(tb.Text, tb.Font).Width + 28);
                tb.Size = new Size(tw, 32);
                tb.Location = new Point(tabX, 42);
                tabX += tw + 6;
            }
            Controls.AddRange(new Control[] { tabGeneral, tabHotkeys, tabRecord });

            pageHost = new Panel { Location = new Point(16, 78), Size = new Size(formW - 32, 262), BackColor = Color.FromArgb(28, 31, 36) };
            Controls.Add(pageHost);

            tabGeneral.Click += (s, e) => SwitchTab(0);
            tabHotkeys.Click += (s, e) => SwitchTab(1);
            tabRecord.Click += (s, e) => SwitchTab(2);

            lblLang = new Label { Text = o.L("language") + "：", Location = new Point(20, 26), AutoSize = true, ForeColor = Color.White };
            cmbLang = new ComboBox { Location = new Point(20 + langLabelW + 8, 20), Width = 240, DropDownStyle = ComboBoxStyle.DropDownList };
            foreach (var k in o.langDict.Keys) cmbLang.Items.Add(k);
            cmbLang.SelectedItem = Language;

            Keys[] keys = { HotkeyStart, HotkeyPause, HotkeyStop, HotkeyToggle };
            hkBoxes = new HotkeyTextBox[4];
            hkLabels = new Label[4];
            int hkBoxX = 20 + hkLabelMax + 10;
            int hkBoxW = Math.Min(280, pageW - hkBoxX - 20);
            for (int i = 0; i < 4; i++)
            {
                hkLabels[i] = new Label { Text = hkTexts[i] + "：", Location = new Point(20, 20 + i * 44 + 4), AutoSize = true, ForeColor = Color.White };
                hkBoxes[i] = new HotkeyTextBox(keys[i]) { Location = new Point(hkBoxX, 20 + i * 44), Width = hkBoxW };
            }

            lblPath = new Label { Text = o.L("path") + "：", Location = new Point(20, 26), AutoSize = true, ForeColor = Color.White };
            int txtX = 20 + pathLabelW + 8;
            int txtW = Math.Max(80, pageW - txtX - browseW - 20 - 10);
            txtPath = new TextBox { Location = new Point(txtX, 20), Width = txtW, Text = SaveDir };
            btnBrowse = new RoundedButton { Text = o.L("browse"), Location = new Point(pageW - 20 - browseW, 18), Size = new Size(browseW, 28), Accent = Form1.CustomConfig.AccentBlue };
            btnBrowse.Click += (s, e) => { using (var f = new FolderBrowserDialog()) if (f.ShowDialog() == DialogResult.OK) txtPath.Text = f.SelectedPath; };

            btnOk = new RoundedButton { Text = o.L("save"), Location = new Point(formW - saveW - 16, 390 - 46), Size = new Size(saveW, 32), Accent = Form1.CustomConfig.AccentGreen };
            btnOk.Click += (s, e) =>
            {
                SaveDir = txtPath.Text;
                Language = cmbLang.SelectedItem?.ToString() ?? Language;
                HotkeyStart = hkBoxes[0].Key; HotkeyPause = hkBoxes[1].Key; HotkeyStop = hkBoxes[2].Key; HotkeyToggle = hkBoxes[3].Key;
                DialogResult = DialogResult.OK; Close();
            };
            Controls.Add(btnOk);

            btnFont.Dispose();
            SwitchTab(0);
            Form1.Plugins.OnSettingsLoad?.Invoke(this);
        }

        private void SwitchTab(int idx)
        {
            tabGeneral.Active = idx == 0; tabHotkeys.Active = idx == 1; tabRecord.Active = idx == 2;
            tabGeneral.Invalidate(); tabHotkeys.Invalidate(); tabRecord.Invalidate();
            pageHost.Controls.Clear();
            if (idx == 0) pageHost.Controls.AddRange(new Control[] { lblLang, cmbLang });
            else if (idx == 1)
            {
                for (int i = 0; i < 4; i++)
                {
                    pageHost.Controls.Add(hkLabels[i]);
                    pageHost.Controls.Add(hkBoxes[i]);
                }
            }
            else pageHost.Controls.AddRange(new Control[] { lblPath, txtPath, btnBrowse });
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = RoundRectHelper.Get(new Rectangle(0, 0, Width - 1, Height - 1), Form1.CustomConfig.WindowRadius))
            {
                using (var bg = new SolidBrush(Form1.CustomConfig.ThemeBg)) e.Graphics.FillPath(bg, path);
                using (var pen = new Pen(Form1.CustomConfig.PanelBorder, 1.2f)) e.Graphics.DrawPath(pen, path);
            }
            using (var pen = new Pen(Form1.CustomConfig.PanelBorder, 1))
            {
                var r = pageHost.Bounds; r.Inflate(1, 1);
                e.Graphics.DrawRectangle(pen, r);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            var old = this.Region;
            using (var path = RoundRectHelper.Get(new Rectangle(0, 0, Width, Height), Form1.CustomConfig.WindowRadius))
                this.Region = new Region(path);
            old?.Dispose();
        }
    }

    public class HotkeyTextBox : TextBox
    {
        public Keys Key { get; private set; } = Keys.None;

        public HotkeyTextBox() : this(Keys.None) { }

        public HotkeyTextBox(Keys initialKey)
        {
            ReadOnly = true; TextAlign = HorizontalAlignment.Center;
            BackColor = Color.FromArgb(40, 44, 52); ForeColor = Color.White;
            SetKey(initialKey);
        }

        public void SetKey(Keys k)
        {
            Key = k;
            Text = FormatKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Modifiers == Keys.None && (e.KeyCode == Keys.Back || e.KeyCode == Keys.Delete || e.KeyCode == Keys.Escape))
            {
                e.SuppressKeyPress = true; e.Handled = true;
                SetKey(Keys.None);
                return;
            }

            if (IsModifierKey(e.KeyCode)) return;

            Keys baseKey = e.KeyCode & Keys.KeyCode & ~(Keys.Control | Keys.Alt | Keys.Shift);
            if (baseKey == Keys.None) return;

            e.SuppressKeyPress = true; e.Handled = true;
            SetKey(baseKey | e.Modifiers);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys mods = keyData & Keys.Modifiers;
            Keys code = keyData & Keys.KeyCode;
            if (code == Keys.None || IsModifierKey(code)) return base.ProcessCmdKey(ref msg, keyData);
            if (mods == Keys.None && (code == Keys.Tab || code == Keys.Enter)) return base.ProcessCmdKey(ref msg, keyData);
            if (mods == Keys.None && (code == Keys.Back || code == Keys.Delete || code == Keys.Escape)) { SetKey(Keys.None); return true; }
            SetKey(code | mods);
            return true;
        }

        public static bool IsModifierKey(Keys k)
        {
            return k == Keys.ControlKey || k == Keys.LControlKey || k == Keys.RControlKey
                || k == Keys.ShiftKey || k == Keys.LShiftKey || k == Keys.RShiftKey
                || k == Keys.Menu || k == Keys.LMenu || k == Keys.RMenu
                || k == Keys.LWin || k == Keys.RWin;
        }

        public static string FormatKey(Keys k)
        {
            var parts = new List<string>();
            if ((k & Keys.Control) == Keys.Control) parts.Add("Ctrl");
            if ((k & Keys.Alt) == Keys.Alt) parts.Add("Alt");
            if ((k & Keys.Shift) == Keys.Shift) parts.Add("Shift");
            Keys baseKey = k & Keys.KeyCode & ~(Keys.Control | Keys.Alt | Keys.Shift);
            if (baseKey != Keys.None) parts.Add(baseKey.ToString());
            return parts.Count == 0 ? "None" : string.Join("+", parts);
        }
    }
}
