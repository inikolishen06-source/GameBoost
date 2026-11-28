// =============================================================================
//  GameBoost - prepares Windows for gaming (any game).
//  Built with the .NET Framework compiler that ships with Windows
//  ("Install GameBoost.bat"), so nothing has to be installed. C# 5 style.
//
//  What it does:
//   * finds running games (Steam, Epic, GOG, Riot, EA, Ubisoft, Xbox,
//     Battle.net and a custom list) and raises their priority;
//   * High/Ultimate Performance power plan while playing;
//   * turns off Xbox Game Bar background recording, enables Windows Game Mode;
//   * clears the standby memory list when free RAM gets low;
//   * background scanner: closes processes that load the CPU (>= 1%);
//   * pauses unneeded Windows services while playing;
//   * "Windows cleanup": reversible debloat with a restore point;
//   * auto mode: everything turns on when a game starts and back after;
//   * UI in 10 languages (lang.tsv, embedded); Russian text is the key.
// =============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using System.ServiceProcess;
using Microsoft.Win32;

namespace GameBoost
{
    // ------------------------------------------------------------------------
    // Languages. The Russian text in the code is the key; translations come
    // from lang.tsv embedded into the exe (columns: ru, en, es, uk, nl, de, pt,
    // fr, pl, it). Missing translation -> English -> Russian.
    static class L
    {
        public static readonly string[] Codes = new string[] { "ru", "en", "es", "uk", "nl", "de", "pt", "fr", "pl", "it" };
        public static readonly string[] Names = new string[] { "Русский", "English", "Español", "Українська", "Nederlands", "Deutsch", "Português", "Français", "Polski", "Italiano" };
        public static string Current = "en";
        static int col = 1;
        static Dictionary<string, string[]> map;

        static void Load()
        {
            map = new Dictionary<string, string[]>();
            try
            {
                using (Stream st = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("lang.tsv"))
                {
                    if (st == null) return;
                    using (StreamReader r = new StreamReader(st, Encoding.UTF8))
                    {
                        string line;
                        while ((line = r.ReadLine()) != null)
                        {
                            if (line.Length == 0 || line.StartsWith("#")) continue;
                            string[] p = line.Split('\t');
                            for (int i = 0; i < p.Length; i++) p[i] = p[i].Replace("\\n", "\n");
                            if (p.Length > 1) map[p[0]] = p;
                        }
                    }
                }
            }
            catch { }
        }

        public static void Init(string configured)
        {
            string code = configured;
            if (string.IsNullOrEmpty(code))
            {
                code = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                if (code == "be") code = "ru";
            }
            int idx = Array.IndexOf(Codes, code);
            if (idx < 0) { code = "en"; idx = 1; }
            Current = code;
            col = idx;
        }

        public static string T(string ru)
        {
            if (ru == null || col == 0) return ru;
            if (map == null) Load();
            string[] p;
            if (!map.TryGetValue(ru, out p)) return ru;
            if (col < p.Length && p[col].Length > 0) return p[col];
            if (p.Length > 1 && p[1].Length > 0) return p[1];
            return ru;
        }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        public class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
            public MEMORYSTATUSEX() { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        [DllImport("ntdll.dll")]
        static extern int NtSetSystemInformation(int infoClass, ref int info, int length);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool LookupPrivilegeValue(string system, string name, out long luid);

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct TOKEN_PRIVILEGES { public int Count; public long Luid; public int Attr; }

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, int len, IntPtr prev, IntPtr retLen);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        public static void GetRam(out double totalGb, out double freeGb)
        {
            MEMORYSTATUSEX m = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(m))
            {
                totalGb = m.ullTotalPhys / 1073741824.0;
                freeGb = m.ullAvailPhys / 1073741824.0;
            }
            else { totalGb = 0; freeGb = 0; }
        }

        static void EnablePrivilege(string name)
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token)) return;
            TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
            tp.Count = 1;
            tp.Attr = 2;
            if (LookupPrivilegeValue(null, name, out tp.Luid))
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            CloseHandle(token);
        }

        // 0 = ok
        public static int PurgeStandbyList()
        {
            EnablePrivilege("SeProfileSingleProcessPrivilege");
            int command = 4; // MemoryPurgeStandbyList
            return NtSetSystemInformation(80, ref command, 4); // SystemMemoryListInformation
        }

        public static string GetProcessPath(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return null;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref size)) return sb.ToString();
                return null;
            }
            finally { CloseHandle(h); }
        }
    }

    // ------------------------------------------------------------------------
    class Settings
    {
        public bool AutoMode = true;
        public bool MinimizeToTray = true;
        public bool AutoPurge = true;
        public bool AutoCloseSafe = true;
        public string Language = "";
        public bool AutoCloseBusy = true;
        public double CpuThreshold = 1.0;
        public int FreeThresholdMb = 1500;
        public List<string> CloseList = new List<string>();
        public List<string> CustomGames = new List<string>();
        public List<string> IgnoreGames = new List<string>();
        // saved state for "restore"
        public string SavedPowerPlan = "";
        public string SavedDvr = "";
        public string SavedCapture = "";
        public string SavedGameMode = "";
        public List<string> ServiceList = new List<string>();
        public List<string> StoppedServices = new List<string>();
        public bool StateSaved = false;
        public int DefaultsVersion = 0;
        public const int CurrentDefaults = 2;

        public static List<string> DefaultServices()
        {
            List<string> r = new List<string>();
            foreach (string[] sv in Sys.ServiceCatalog) { if (sv[2] == "1") r.Add(sv[0]); }
            return r;
        }

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameBoost"); }
        }
        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        static List<string> SplitList(string s)
        {
            List<string> r = new List<string>();
            foreach (string p in s.Split('|'))
            {
                string t = p.Trim();
                if (t.Length > 0) r.Add(t);
            }
            return r;
        }

        public static Settings Load()
        {
            Settings s = new Settings();
            s.CloseList = new List<string>(new string[] { "chrome", "msedge", "Spotify", "FL64", "Comfy Desktop", "OneDrive", "Widgets", "PhoneExperienceHost" });
            s.ServiceList = DefaultServices();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "AutoMode": s.AutoMode = v == "1"; break;
                        case "MinimizeToTray": s.MinimizeToTray = v == "1"; break;
                        case "AutoPurge": s.AutoPurge = v == "1"; break;
                        case "AutoCloseSafe": s.AutoCloseSafe = v == "1"; break;
                        case "Language": s.Language = v; break;
                        case "AutoCloseBusy": s.AutoCloseBusy = v == "1"; break;
                        case "CpuThreshold":
                            double ct;
                            if (double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out ct)) s.CpuThreshold = ct;
                            break;
                        case "FreeThresholdMb": int.TryParse(v, out s.FreeThresholdMb); break;
                        case "CloseList": s.CloseList = SplitList(v); break;
                        case "CustomGames": s.CustomGames = SplitList(v); break;
                        case "IgnoreGames": s.IgnoreGames = SplitList(v); break;
                        case "SavedPowerPlan": s.SavedPowerPlan = v; break;
                        case "SavedDvr": s.SavedDvr = v; break;
                        case "SavedCapture": s.SavedCapture = v; break;
                        case "SavedGameMode": s.SavedGameMode = v; break;
                        case "ServiceList": s.ServiceList = SplitList(v); break;
                        case "StoppedServices": s.StoppedServices = SplitList(v); break;
                        case "StateSaved": s.StateSaved = v == "1"; break;
                        case "DefaultsVersion": int.TryParse(v, out s.DefaultsVersion); break;
                    }
                }
                if (s.FreeThresholdMb < 256) s.FreeThresholdMb = 1500;
                // new version: add the newly listed unneeded services to the ticked ones
                if (s.DefaultsVersion < CurrentDefaults)
                {
                    foreach (string n in DefaultServices())
                        if (!s.ServiceList.Contains(n, StringComparer.OrdinalIgnoreCase)) s.ServiceList.Add(n);
                }
                if (s.CpuThreshold < 0.1 || s.CpuThreshold > 50) s.CpuThreshold = 1.0;
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                List<string> l = new List<string>();
                l.Add("AutoMode=" + (AutoMode ? "1" : "0"));
                l.Add("MinimizeToTray=" + (MinimizeToTray ? "1" : "0"));
                l.Add("AutoPurge=" + (AutoPurge ? "1" : "0"));
                l.Add("AutoCloseSafe=" + (AutoCloseSafe ? "1" : "0"));
                l.Add("Language=" + Language);
                l.Add("AutoCloseBusy=" + (AutoCloseBusy ? "1" : "0"));
                l.Add("CpuThreshold=" + CpuThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture));
                l.Add("FreeThresholdMb=" + FreeThresholdMb);
                l.Add("CloseList=" + string.Join("|", CloseList.ToArray()));
                l.Add("CustomGames=" + string.Join("|", CustomGames.ToArray()));
                l.Add("IgnoreGames=" + string.Join("|", IgnoreGames.ToArray()));
                l.Add("SavedPowerPlan=" + SavedPowerPlan);
                l.Add("SavedDvr=" + SavedDvr);
                l.Add("SavedCapture=" + SavedCapture);
                l.Add("SavedGameMode=" + SavedGameMode);
                l.Add("ServiceList=" + string.Join("|", ServiceList.ToArray()));
                l.Add("StoppedServices=" + string.Join("|", StoppedServices.ToArray()));
                l.Add("StateSaved=" + (StateSaved ? "1" : "0"));
                l.Add("DefaultsVersion=" + CurrentDefaults);
                File.WriteAllLines(FilePath, l.ToArray(), Encoding.UTF8);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------------
    class ProcInfo
    {
        public string Name;
        public int Count;
        public long Bytes;
        public string Path;
        public bool HasWindow;
        public List<int> Pids = new List<int>();
    }

    static class Sys
    {
        static readonly string[] GameFolders = new string[] {
            "\\steamapps\\common\\", "\\epic games\\", "\\gog galaxy\\games\\", "\\gog games\\",
            "\\riot games\\", "\\xboxgames\\", "\\ea games\\", "\\origin games\\",
            "\\ubisoft game launcher\\games\\", "\\battle.net\\games\\", "\\games\\"
        };
        // launchers, helpers, anti-cheat: never treated as games
        static readonly string[] NotGameParts = new string[] {
            "launcher", "crashhandler", "crashreport", "updater", "helper", "easyanticheat",
            "beservice", "battleye", "cefprocess", "cefsubprocess", "webhelper", "overlay",
            "installer", "setup", "redist", "unins", "service", "steam", "galaxyclient",
            "epicgames", "riotclient", "eadesktop", "ubisoftconnect", "upc", "battle.net",
            "agent", "vc_redist", "dxsetup", "python", "node", "java_launcher"
        };
        // never offered for closing
        public static readonly HashSet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "explorer", "dwm", "csrss", "winlogon", "wininit", "services", "lsass", "svchost", "smss",
            "System", "Idle", "Registry", "fontdrvhost", "sihost", "ctfmon", "taskhostw", "RuntimeBroker",
            "StartMenuExperienceHost", "SearchHost", "ShellExperienceHost", "TextInputHost", "audiodg",
            "MsMpEng", "SecurityHealthService", "SecurityHealthSystray", "taskmgr", "conhost",
            "ApplicationFrameHost", "SystemSettings", "LockApp", "dllhost", "spoolsv", "WmiPrvSE",
            "GameBoost", "steam", "steamwebhelper", "Discord", "nvcontainer", "NVDisplay.Container",
            "claude", "Claude", "obs64", "obs32", "obs", "voicemeeter", "voicemeeterpro", "voicemeeter8",
            "voicemeeter8x64", "Streamlabs OBS", "NVIDIA Share", "nvsphelper64",
            // anti-cheat and game services: closing them kicks you out of games
            "steamservice", "GameOverlayUI", "EasyAntiCheat", "EasyAntiCheat_EOS", "EasyAntiCheat_Setup",
            "BEService", "BEService_x64", "BEServices", "vgc", "vgtray", "FACEIT", "FACEITService", "faceitclient",
            "EAAntiCheat.GameService", "EAAntiCheat.GameServiceLauncher", "PnkBstrA", "PnkBstrB",
            "xigncode", "nProtect", "GameMon", "GameMon64", "ACE-Tray", "SGuard64", "SGuardSvc64"
        };

        public static bool LooksLikeGame(string name, string path, long bytes, Settings st)
        {
            if (st.IgnoreGames.Contains(name, StringComparer.OrdinalIgnoreCase)) return false;
            if (st.CustomGames.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrEmpty(path)) return false;
            string lp = path.ToLowerInvariant();
            string ln = name.ToLowerInvariant();
            bool inGameFolder = false;
            foreach (string f in GameFolders) { if (lp.Contains(f)) { inGameFolder = true; break; } }
            if (!inGameFolder) return false;
            foreach (string n in NotGameParts) { if (ln.Contains(n)) return false; }
            // real games use a lot of memory; this filters out small tools in game folders
            return bytes >= 300L * 1024 * 1024;
        }

        public static Dictionary<string, ProcInfo> Snapshot()
        {
            Dictionary<string, ProcInfo> map = new Dictionary<string, ProcInfo>(StringComparer.OrdinalIgnoreCase);
            Process[] all = Process.GetProcesses();
            foreach (Process p in all)
            {
                try
                {
                    string name = p.ProcessName;
                    ProcInfo pi;
                    if (!map.TryGetValue(name, out pi))
                    {
                        pi = new ProcInfo();
                        pi.Name = name;
                        map[name] = pi;
                    }
                    pi.Count++;
                    pi.Pids.Add(p.Id);
                    try { pi.Bytes += p.WorkingSet64; } catch { }
                    if (pi.Path == null) pi.Path = Native.GetProcessPath(p.Id);
                    try { if (p.MainWindowHandle != IntPtr.Zero) pi.HasWindow = true; } catch { }
                }
                catch { }
                finally { p.Dispose(); }
            }
            return map;
        }

        public static string RunCapture(string exe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(10000);
                    return o;
                }
            }
            catch (Exception e) { return "ERR " + e.Message; }
        }

        public static string ActivePowerPlan()
        {
            string o = RunCapture("powercfg", "/getactivescheme");
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(o, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            return m.Success ? m.Value : "";
        }

        public const string UltimatePlan = "e9a42b02-d5df-448d-aa00-03f14749eb61";
        public const string HighPlan = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

        public static string SetFastPowerPlan()
        {
            string list = RunCapture("powercfg", "/list");
            if (list.ToLowerInvariant().Contains(UltimatePlan))
            {
                RunCapture("powercfg", "/setactive " + UltimatePlan);
                return L.T("Максимальная производительность");
            }
            RunCapture("powercfg", "/setactive " + HighPlan);
            return L.T("Высокая производительность");
        }

        public static string ReadDword(string keyPath, string name)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(keyPath))
                {
                    if (k == null) return "";
                    object v = k.GetValue(name);
                    return v == null ? "" : Convert.ToString(v);
                }
            }
            catch { return ""; }
        }

        public static void WriteDword(string keyPath, string name, string value)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    if (k == null) return;
                    if (string.IsNullOrEmpty(value)) k.DeleteValue(name, false);
                    else k.SetValue(name, int.Parse(value), RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        // Windows services that are safe to PAUSE while a game runs. They are
        // only stopped (startup type is not changed) and started again after.
        // { name, description, ticked by default }
        public static readonly string[][] ServiceCatalog = new string[][] {
            new string[] { "WSearch", "Индексирование поиска Windows (грузит диск)", "1" },
            new string[] { "SysMain", "SysMain / Superfetch (предзагрузка, грузит диск и ОЗУ)", "1" },
            new string[] { "DiagTrack", "Телеметрия Microsoft (Connected User Experiences)", "1" },
            new string[] { "dmwappushservice", "Маршрутизация push-сообщений телеметрии", "1" },
            new string[] { "WerSvc", "Отчёты об ошибках Windows", "1" },
            new string[] { "PcaSvc", "Помощник по совместимости программ", "1" },
            new string[] { "DPS", "Служба политики диагностики", "1" },
            new string[] { "WdiServiceHost", "Узел службы диагностики", "1" },
            new string[] { "WdiSystemHost", "Узел системы диагностики", "1" },
            new string[] { "diagnosticshub.standardcollector.service", "Сборщик данных диагностики Microsoft", "1" },
            new string[] { "TrkWks", "Клиент отслеживания изменившихся связей", "1" },
            new string[] { "DoSvc", "Оптимизация доставки (раздача обновлений другим ПК)", "1" },
            new string[] { "edgeupdate", "Обновление Microsoft Edge", "1" },
            new string[] { "edgeupdatem", "Обновление Microsoft Edge (2)", "1" },
            new string[] { "MicrosoftEdgeElevationService", "Служба повышения прав Edge", "1" },
            new string[] { "gupdate", "Обновление Google", "1" },
            new string[] { "gupdatem", "Обновление Google (2)", "1" },
            new string[] { "GoogleChromeElevationService", "Служба повышения прав Chrome", "1" },
            new string[] { "AdobeARMservice", "Обновление Adobe Acrobat", "1" },
            new string[] { "AdobeUpdateService", "Обновление Adobe", "1" },
            new string[] { "MozillaMaintenance", "Обновление Firefox", "1" },
            new string[] { "brave", "Обновление Brave", "1" },
            new string[] { "bravem", "Обновление Brave (2)", "1" },
            new string[] { "MapsBroker", "Загрузка офлайн-карт", "1" },
            new string[] { "lfsvc", "Геолокация", "1" },
            new string[] { "WMPNetworkSvc", "Общий доступ к медиатеке Windows Media", "1" },
            new string[] { "wisvc", "Программа предварительной оценки Windows (Insider)", "1" },
            new string[] { "RetailDemo", "Демо-режим магазина", "1" },
            new string[] { "Fax", "Факс", "1" },
            new string[] { "AJRouter", "Маршрутизатор AllJoyn (умный дом)", "1" },
            new string[] { "WalletService", "Кошелёк Windows", "1" },
            new string[] { "SEMgrSvc", "Платежи и NFC", "1" },
            new string[] { "PhoneSvc", "Телефония (звонки с ПК)", "1" },
            new string[] { "RemoteRegistry", "Удалённый реестр", "1" },
            new string[] { "RemoteAccess", "Маршрутизация и удалённый доступ (VPN-сервер)", "0" },
            new string[] { "SharedAccess", "Общий доступ к интернету (ICS, хот-спот)", "0" },
            new string[] { "icssvc", "Мобильный хот-спот", "0" },
            new string[] { "SCardSvr", "Смарт-карты", "1" },
            new string[] { "ScDeviceEnum", "Перечисление смарт-карт", "1" },
            new string[] { "XboxGipSvc", "Аксессуары Xbox (обновление прошивки геймпада)", "0" },
            new string[] { "wuauserv", "Центр обновления Windows (скачивание обновлений)", "0" },
            new string[] { "UsoSvc", "Оркестратор обновлений Windows", "0" },
            new string[] { "BITS", "Фоновая передача файлов (загрузки обновлений)", "0" },
            new string[] { "ClickToRunSvc", "Microsoft Office Click-to-Run", "0" },
            new string[] { "Spooler", "Диспетчер печати (если не печатаешь во время игры)", "0" },
            new string[] { "PrintNotify", "Уведомления принтера", "0" },
            new string[] { "WbioSrvc", "Биометрия (отпечаток пальца, Windows Hello)", "0" },
            new string[] { "CDPSvc", "Платформа подключённых устройств", "0" },
            new string[] { "SSDPSRV", "Обнаружение SSDP (поиск устройств в сети)", "0" },
            new string[] { "upnphost", "Узел UPnP-устройств", "0" },
            new string[] { "WpnService", "Push-уведомления Windows", "0" },
            new string[] { "TabletInputService", "Сенсорная клавиатура и рукописный ввод (может сломать ввод в поиске)", "0" },
            new string[] { "stisvc", "Сканеры и камеры (WIA)", "0" },
            new string[] { "FrameServer", "Камера Windows (Frame Server)", "0" }
        };

        public static string ServiceStatus(string name)
        {
            try
            {
                using (ServiceController sc = new ServiceController(name))
                {
                    return sc.Status == ServiceControllerStatus.Running ? L.T("работает") :
                           sc.Status == ServiceControllerStatus.Stopped ? L.T("остановлена") : sc.Status.ToString();
                }
            }
            catch { return L.T("нет в системе"); }
        }

        // true if it was running and is now stopped
        public static bool StopService(string name, out string error)
        {
            error = null;
            try
            {
                using (ServiceController sc = new ServiceController(name))
                {
                    if (sc.Status != ServiceControllerStatus.Running) return false;
                    if (!sc.CanStop) { error = L.T("не останавливается"); return false; }
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
                    return true;
                }
            }
            catch (Exception e) { error = e.Message; return false; }
        }

        public static void StartService(string name)
        {
            try
            {
                using (ServiceController sc = new ServiceController(name))
                {
                    if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
                }
            }
            catch { }
        }

        public const string KeyDvr = @"System\GameConfigStore";
        public const string KeyCapture = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";
        public const string KeyGameBar = @"Software\Microsoft\GameBar";
    }


    // ------------------------------------------------------------------------
    // Background scanner: finds processes that slow the PC down.
    //  * known background software (updaters, launchers, cloud sync,
    //    telemetry, Windows extras, peripheral utilities, chat/music...);
    //  * any other user program that is using CPU (>= 3%) or a lot of memory.
    // "Safe" ones hold no user work and are closed automatically in game
    // mode (if enabled); the rest only when ticked.
    class ScanResult
    {
        public string Name;
        public string Title;
        public string Category;
        public double Cpu;
        public long Mb;
        public bool Safe;
        public bool Recommended;
    }

    static class Scanner
    {
        // name -> { title, category, safe(1/0) }
        static readonly Dictionary<string, string[]> Known = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        // launcher -> folder part of games it serves (kept while such a game runs)
        static readonly Dictionary<string, string> LauncherOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static void K(string cat, bool safe, string title, params string[] names)
        {
            foreach (string n in names) Known[n] = new string[] { title, cat, safe ? "1" : "0" };
        }

        static Scanner()
        {
            const string UPD = "Обновлятор";
            const string SYNC = "Облачная синхронизация";
            const string LAUNCH = "Игровой лаунчер";
            const string WIN = "Фон Windows";
            const string TEL = "Телеметрия";
            const string PERI = "Утилита периферии (RGB, макросы)";
            const string CHAT = "Общение / музыка";
            const string WORK = "Программа (может быть несохранённая работа)";
            const string REM = "Удалённый доступ";

            K(UPD, true, "Обновление Google", "GoogleUpdate", "GoogleCrashHandler", "GoogleCrashHandler64");
            K(UPD, true, "Обновление Edge", "MicrosoftEdgeUpdate", "msedgewebview2_update");
            K(UPD, true, "Обновление Adobe", "AdobeARM", "AdobeUpdateService", "AGSService", "AdobeIPCBroker", "CCXProcess", "CoreSync", "Creative Cloud", "Adobe Desktop Service");
            K(UPD, true, "Обновление Java", "jusched", "jucheck");
            K(UPD, true, "CCleaner", "CCleaner", "CCleaner64", "CCleanerBrowserUpdate");
            K(UPD, true, "Обновление Opera", "opera_autoupdate");
            K(UPD, true, "Обновление Brave", "BraveUpdate");
            K(UPD, true, "Обновление драйверов", "DriverBooster", "DriverEasy", "SDTray");
            K(UPD, true, "Обновление Microsoft Office", "OfficeClickToRun", "OfficeC2RClient");

            K(SYNC, true, "OneDrive", "OneDrive", "FileCoAuth");
            K(SYNC, true, "Dropbox", "Dropbox");
            K(SYNC, true, "Google Диск", "GoogleDriveFS");
            K(SYNC, true, "Яндекс Диск", "YandexDisk2", "YandexDisk");
            K(SYNC, true, "MEGA", "MEGAsync");
            K(SYNC, true, "iCloud", "iCloudServices", "iCloudDrive", "iCloudPhotos", "APSDaemon");

            K(LAUNCH, true, "Epic Games Launcher", "EpicGamesLauncher", "EpicWebHelper", "EpicOnlineServicesHost");
            K(LAUNCH, true, "Battle.net", "Battle.net");
            K(LAUNCH, true, "EA App", "EADesktop", "EABackgroundService", "EALocalHostSvc", "Origin", "OriginWebHelperService");
            K(LAUNCH, true, "Ubisoft Connect", "upc", "UbisoftConnect", "UplayWebCore", "UbisoftGameLauncher", "UbisoftGameLauncher64");
            K(LAUNCH, true, "GOG Galaxy", "GalaxyClient", "GalaxyClient Helper", "GOG Galaxy Notifications Renderer");
            K(LAUNCH, true, "Riot Client", "RiotClientServices", "RiotClientUx", "RiotClientUxRender", "RiotClientCrashHandler");
            K(LAUNCH, true, "Rockstar Launcher", "RockstarService", "SocialClubHelper");
            K(LAUNCH, true, "Lunar / Prism / Modrinth", "Modrinth App", "ModrinthApp");
            LauncherOf["EpicGamesLauncher"] = "\\epic games\\"; LauncherOf["EpicWebHelper"] = "\\epic games\\";
            LauncherOf["EpicOnlineServicesHost"] = "\\epic games\\";
            LauncherOf["Battle.net"] = "\\battle.net\\"; 
            LauncherOf["EADesktop"] = "\\ea games\\"; LauncherOf["EABackgroundService"] = "\\ea games\\";
            LauncherOf["EALocalHostSvc"] = "\\ea games\\"; LauncherOf["Origin"] = "\\origin games\\";
            LauncherOf["upc"] = "\\ubisoft game launcher\\"; LauncherOf["UbisoftConnect"] = "\\ubisoft game launcher\\";
            LauncherOf["UplayWebCore"] = "\\ubisoft game launcher\\"; LauncherOf["UbisoftGameLauncher"] = "\\ubisoft game launcher\\";
            LauncherOf["UbisoftGameLauncher64"] = "\\ubisoft game launcher\\";
            LauncherOf["GalaxyClient"] = "\\gog"; LauncherOf["GalaxyClient Helper"] = "\\gog";
            LauncherOf["RiotClientServices"] = "\\riot games\\"; LauncherOf["RiotClientUx"] = "\\riot games\\";
            LauncherOf["RiotClientUxRender"] = "\\riot games\\";
            LauncherOf["RockstarService"] = "\\rockstar games\\"; LauncherOf["SocialClubHelper"] = "\\rockstar games\\";

            K(WIN, true, "Виджеты Windows", "Widgets", "WidgetService");
            K(WIN, true, "Связь с телефоном", "PhoneExperienceHost", "YourPhone", "YourPhoneServer");
            K(WIN, true, "Cortana", "Cortana");
            K(WIN, true, "Skype", "Skype", "SkypeApp", "SkypeBackgroundHost", "SkypeBridge");
            K(WIN, true, "Почта и календарь", "HxTsr", "HxCalendarAppImm", "HxAccounts");
            K(WIN, true, "Фото (фон)", "Microsoft.Photos", "PhotosService");
            K(WIN, true, "Copilot", "Copilot", "M365Copilot");
            K(WIN, true, "Copilot / Recall (фон)", "AIXHost");
            K(WIN, true, "Microsoft Teams", "Teams", "ms-teams", "msteams");
            K(WIN, true, "Новости и интересы (лента)", "MicrosoftStartFeedProvider", "WebExperienceHostApp", "msnfeed");
            K(WIN, true, "Продолжение на ПК (Cross Device)", "CrossDeviceResume", "CrossDeviceService");
            K(WIN, true, "Xbox Game Bar (оверлей)", "GameBar", "GameBarFTServer", "GameBarPresenceWriter", "XboxGameBarWidgets", "XboxGameBarSpotify");
            K(WIN, true, "Microsoft Store (фон)", "WinStore.App", "WinStore");
            K(WIN, true, "Кино и ТВ / Медиаплеер (фон)", "Video.UI", "Microsoft.Media.Player", "Music.UI");
            K(WIN, true, "Clipchamp", "Clipchamp");
            K(WIN, true, "Bing (обои, поиск)", "BingWallpaper", "BingSvc");
            K(WIN, true, "Начало работы / советы Windows", "WhatsNew", "Microsoft.Getstarted", "GetHelp");
            K(WIN, true, "Карты Windows", "MapsApp");
            K(WIN, true, "Голосовой ввод (загрузка моделей)", "SpeechRuntime", "SpeechModelDownload");
            K(WIN, true, "Настройка после обновления (OOBE)", "UserOOBEBroker");
            K(WIN, true, "Обновление OneDrive", "OneDriveStandaloneUpdater", "FileSyncHelper", "Microsoft.SharePoint");
            K(WIN, true, "Поиск обновлений Windows (воркер)", "MoUsoCoreWorker", "musNotification", "musNotificationUx");
            K(WIN, true, "Microsoft 365 / Office (фон)", "OfficeHubTaskHost", "Microsoft.Office.Hub");
            K(WIN, true, "Люди / Контакты", "PeopleApp");
            K(WIN, true, "Ножницы (фон)", "ScreenClippingHost");
            K(TEL, true, "Сборщик телеметрии", "DiagTrackRunner", "AggregatorHost");
            K(TEL, true, "Инвентаризация программ (телеметрия)", "InventoryAgent");
            K(CHAT, false, "Новый Outlook", "olk");
            K(CHAT, false, "Приложение Xbox", "XboxPcApp", "XboxPcAppFT", "XboxApp");
            K(TEL, true, "Проверка совместимости (телеметрия)", "CompatTelRunner");
            K(TEL, true, "Перепись устройства (телеметрия)", "DeviceCensus");
            K(TEL, true, "Отчёт об ошибке Windows", "WerFault", "wermgr");

            K(PERI, false, "Razer Synapse", "RazerAppEngine", "Razer Synapse 3", "Razer Synapse Service Process", "RazerCentralService");
            K(PERI, false, "Corsair iCUE", "iCUE", "iCUEDevicePluginHost");
            K(PERI, false, "Logitech G HUB", "lghub", "lghub_agent", "lghub_system_tray");
            K(PERI, false, "SteelSeries GG", "SteelSeriesGG", "SteelSeriesEngine");
            K(PERI, false, "MSI Center / Dragon Center", "MSI.CentralServer", "MSI_Central_Service", "Dragon Center");
            K(PERI, false, "Armoury Crate", "ArmouryCrate", "ArmourySocketServer", "ArmouryCrate.UserSessionHelper");
            K(PERI, false, "NZXT CAM", "NZXT CAM");
            K(PERI, false, "Wallpaper Engine", "wallpaper32", "wallpaper64");

            K(CHAT, false, "Spotify", "Spotify");
            K(CHAT, false, "Telegram", "Telegram");
            K(CHAT, false, "WhatsApp", "WhatsApp");
            K(CHAT, false, "Viber", "Viber");
            K(CHAT, false, "Zoom", "Zoom");
            K(CHAT, false, "Slack", "slack");
            K(CHAT, false, "Яндекс Музыка", "Яндекс Музыка", "YandexMusic");

            K(WORK, false, "Google Chrome", "chrome");
            K(WORK, false, "Microsoft Edge", "msedge");
            K(WORK, false, "Firefox", "firefox");
            K(WORK, false, "Opera", "opera");
            K(WORK, false, "Яндекс Браузер", "browser");
            K(WORK, false, "Brave", "brave");
            K(WORK, false, "FL Studio", "FL64", "FL");
            K(WORK, false, "Comfy Desktop / ComfyUI", "Comfy Desktop");
            K(WORK, false, "Photoshop", "Photoshop");
            K(WORK, false, "Premiere Pro", "Adobe Premiere Pro");
            K(WORK, false, "After Effects", "AfterFX");
            K(WORK, false, "Blender", "blender");
            K(WORK, false, "VS Code", "Code");
            K(WORK, false, "uTorrent / BitTorrent / qBittorrent", "uTorrent", "BitTorrent", "qbittorrent");

            K(REM, false, "AnyDesk", "AnyDesk");
            K(REM, false, "TeamViewer", "TeamViewer");
        }

        static bool KeptForGame(string name, List<ProcInfo> games)
        {
            string part;
            if (!LauncherOf.TryGetValue(name, out part)) return false;
            foreach (ProcInfo g in games)
            {
                if (g.Path != null && g.Path.ToLowerInvariant().Contains(part)) return true;
            }
            return false;
        }

        static bool IsSystemPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return true;   // no access -> system / protected
            string lp = path.ToLowerInvariant();
            return lp.Contains("\\windows\\") || lp.Contains("\\windowsapps\\microsoft.windows")
                || lp.Contains("\\nvidia corporation\\") || lp.Contains("\\amd\\") || lp.Contains("\\realtek\\")
                || lp.Contains("\\intel\\") || lp.Contains("\\windows defender\\") || lp.Contains("\\microsoft\\edgewebview\\");
        }

        // auto=false: full scan for the list (everything >= threshold is shown)
        // auto=true : game mode - what may be closed without asking:
        //             known "safe" software + window-less background processes
        //             using >= threshold CPU (no open documents in them)
        public static List<ScanResult> Scan(Settings st, List<ProcInfo> games, bool auto)
        {
            Dictionary<string, ProcInfo> snap = Sys.Snapshot();
            bool measure = !auto || st.AutoCloseBusy;
            Dictionary<string, double> cpu = measure ? MeasureCpu(1500) : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            double th = st.CpuThreshold;

            HashSet<string> gameNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProcInfo g in games) gameNames.Add(g.Name);

            List<ScanResult> res = new List<ScanResult>();
            foreach (ProcInfo pi in snap.Values)
            {
                if (Sys.Protected.Contains(pi.Name) || gameNames.Contains(pi.Name)) continue;
                if (KeptForGame(pi.Name, games)) continue;
                double c = 0;
                cpu.TryGetValue(pi.Name, out c);
                long mb = pi.Bytes / 1048576;
                bool busy = c >= th;
                string[] k;
                ScanResult r = null;
                bool userWork = false;
                if (Known.TryGetValue(pi.Name, out k))
                {
                    r = new ScanResult();
                    r.Title = k[0];
                    r.Category = k[1];
                    r.Safe = k[2] == "1";
                    userWork = k[1].StartsWith("Программа") || k[1].StartsWith("Общение");
                    r.Recommended = r.Safe || busy || mb >= 500;
                }
                else if (!IsSystemPath(pi.Path) && (busy || mb >= 500))
                {
                    r = new ScanResult();
                    r.Title = Path.GetFileName(pi.Path);
                    r.Category = busy ? L.T("Нагружает процессор") : L.T("Занимает много памяти");
                    r.Safe = false;
                    userWork = pi.HasWindow;
                    r.Recommended = true;
                }
                if (r == null) continue;
                if (auto)
                {
                    bool closeIt = (st.AutoCloseSafe && r.Safe)
                        || (st.AutoCloseBusy && busy && !pi.HasWindow && !userWork);
                    if (!closeIt) continue;
                }
                r.Name = pi.Name;
                r.Cpu = c;
                r.Mb = mb;
                res.Add(r);
            }
            res.Sort(delegate (ScanResult a, ScanResult b)
            {
                if (a.Recommended != b.Recommended) return a.Recommended ? -1 : 1;
                double wa = a.Cpu * 100 + a.Mb, wb = b.Cpu * 100 + b.Mb;
                return wb.CompareTo(wa);
            });
            return res;
        }

        // CPU % per process name over the interval (100% = all cores busy)
        static Dictionary<string, double> MeasureCpu(int ms)
        {
            Dictionary<int, double> t0 = new Dictionary<int, double>();
            Dictionary<int, string> names = new Dictionary<int, string>();
            foreach (Process p in Process.GetProcesses())
            {
                try { t0[p.Id] = p.TotalProcessorTime.TotalMilliseconds; names[p.Id] = p.ProcessName; } catch { }
                finally { p.Dispose(); }
            }
            Stopwatch sw = Stopwatch.StartNew();
            System.Threading.Thread.Sleep(ms);
            double elapsed = Math.Max(1, sw.Elapsed.TotalMilliseconds) * Environment.ProcessorCount;
            Dictionary<string, double> res = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    double before;
                    if (t0.TryGetValue(p.Id, out before))
                    {
                        double d = p.TotalProcessorTime.TotalMilliseconds - before;
                        double pct = d * 100.0 / elapsed;
                        double cur;
                        res.TryGetValue(p.ProcessName, out cur);
                        res[p.ProcessName] = cur + pct;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
            return res;
        }

        public static void Close(string name)
        {
            if (Sys.Protected.Contains(name)) return;
            Process[] ps = Process.GetProcessesByName(name);
            foreach (Process p in ps) { try { p.CloseMainWindow(); } catch { } }
            System.Threading.Thread.Sleep(600);
            ps = Process.GetProcessesByName(name);
            foreach (Process p in ps) { try { p.Kill(); } catch { } finally { p.Dispose(); } }
        }
    }

    // ------------------------------------------------------------------------
    // ------------------------------------------------------------------------
    // "Как новая система": permanent, reversible Windows clean-up.
    // Every registry value, service start type and scheduled task state is
    // written to cleanup_backup.txt before it is changed, so "Откатить"
    // puts everything back. A system restore point is created first.
    // Not touched on purpose: Defender, Windows Update, Store, Xbox/Game Pass,
    // Edge/WebView2, drivers, network, audio, input.
    class CleanupGroup
    {
        public string Id;
        public string Title;
        public bool Default;
        public List<string[]> Regs = new List<string[]>();   // hive, path, name, value
        public List<string[]> Svcs = new List<string[]>();   // name, start (3 manual, 4 disabled)
        public List<string> Tasks = new List<string>();
        public List<string> Apps = new List<string>();
        public bool Temp;
    }

    static class Cleanup
    {
        public static readonly List<CleanupGroup> Groups = new List<CleanupGroup>();

        static CleanupGroup G(string id, string title, bool def)
        {
            CleanupGroup g = new CleanupGroup();
            g.Id = id; g.Title = title; g.Default = def;
            Groups.Add(g);
            return g;
        }
        static void R(CleanupGroup g, string hive, string path, string name, int value)
        {
            g.Regs.Add(new string[] { hive, path, name, value.ToString() });
        }

        static Cleanup()
        {
            CleanupGroup g;
            g = G("telemetry", "Телеметрия и сбор данных Microsoft (службы, задачи, рекламный ID)", true);
            g.Svcs.Add(new string[] { "DiagTrack", "4" });
            g.Svcs.Add(new string[] { "dmwappushservice", "4" });
            R(g, "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0);
            R(g, "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", 1);
            R(g, "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 1);
            R(g, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0);
            R(g, "HKCU", @"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0);
            g.Tasks.AddRange(new string[] {
                @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
                @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
                @"\Microsoft\Windows\Application Experience\StartupAppTask",
                @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
                @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
                @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector",
                @"\Microsoft\Windows\Feedback\Siuf\DmClient",
                @"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload",
                @"\Microsoft\Windows\Windows Error Reporting\QueueReporting",
                @"\Microsoft\Windows\Autochk\Proxy"
            });

            g = G("ads", "Реклама, «советы» и тихая установка приложений-мусора", true);
            string cdm = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
            foreach (string n in new string[] { "SilentInstalledAppsEnabled", "SystemPaneSuggestionsEnabled", "SoftLandingEnabled",
                "PreInstalledAppsEnabled", "OemPreInstalledAppsEnabled", "PreInstalledAppsEverEnabled", "RotatingLockScreenOverlayEnabled",
                "SubscribedContent-338387Enabled", "SubscribedContent-338388Enabled", "SubscribedContent-338389Enabled",
                "SubscribedContent-338393Enabled", "SubscribedContent-353694Enabled", "SubscribedContent-353696Enabled",
                "SubscribedContent-310093Enabled", "SubscribedContent-353698Enabled" })
                R(g, "HKCU", cdm, n, 0);
            R(g, "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1);
            R(g, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_IrisRecommendations", 0);
            R(g, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowSyncProviderNotifications", 0);
            R(g, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0);

            g = G("ai", "Виджеты, лента новостей, Copilot и Recall", true);
            R(g, "HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0);
            R(g, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 0);
            R(g, "HKCU", @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
            R(g, "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
            R(g, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowCopilotButton", 0);
            R(g, "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1);
            R(g, "HKCU", @"Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1);

            g = G("search", "Bing и реклама в поиске меню Пуск (локальный поиск остаётся)", true);
            R(g, "HKCU", @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1);
            R(g, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0);
            R(g, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsDynamicSearchBoxEnabled", 0);

            g = G("gamedvr", "Фоновая запись Xbox Game Bar (навсегда; сам Game Bar остаётся)", true);
            R(g, "HKCU", @"System\GameConfigStore", "GameDVR_Enabled", 0);
            R(g, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
            R(g, "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0);

            g = G("services", "Ненужные службы: запуск «вручную»/«отключена» (Windows включит нужные сама)", true);
            foreach (string[] sv in new string[][] {
                new string[] { "RetailDemo", "4" }, new string[] { "Fax", "4" }, new string[] { "MapsBroker", "4" },
                new string[] { "WMPNetworkSvc", "4" }, new string[] { "AJRouter", "4" }, new string[] { "RemoteRegistry", "4" },
                new string[] { "wisvc", "3" }, new string[] { "WalletService", "3" }, new string[] { "PhoneSvc", "3" },
                new string[] { "WerSvc", "3" }, new string[] { "TrkWks", "3" }, new string[] { "lfsvc", "3" },
                new string[] { "SEMgrSvc", "3" }, new string[] { "diagnosticshub.standardcollector.service", "3" },
                new string[] { "PcaSvc", "3" }, new string[] { "DPS", "3" } })
                g.Svcs.Add(sv);

            g = G("apps", "Удалить встроенный мусор: Clipchamp, Новости, Погода, Пасьянсы, Советы, Feedback Hub, Карты, Teams, Outlook (new), Copilot, Кино и ТВ, Office Hub, Power Automate, To Do, Skype, 3D, Dev Home", true);
            g.Apps.AddRange(new string[] {
                "Clipchamp.Clipchamp", "Microsoft.BingNews", "Microsoft.BingWeather", "Microsoft.BingSearch",
                "Microsoft.GetHelp", "Microsoft.Getstarted", "Microsoft.MicrosoftSolitaireCollection",
                "Microsoft.People", "Microsoft.PowerAutomateDesktop", "Microsoft.Todos", "Microsoft.WindowsFeedbackHub",
                "Microsoft.WindowsMaps", "Microsoft.MicrosoftOfficeHub", "Microsoft.549981C3F5F10", "MicrosoftTeams",
                "MSTeams", "Microsoft.OutlookForWindows", "Microsoft.Windows.DevHome", "Microsoft.Copilot",
                "Microsoft.Microsoft3DViewer", "Microsoft.MixedReality.Portal", "Microsoft.SkypeApp", "Microsoft.ZuneVideo",
                "Microsoft.WindowsCommunicationsApps"
            });

            g = G("background", "Запретить приложениям из Магазина работать в фоне (уведомления у них могут пропасть)", false);
            R(g, "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsRunInBackground", 2);

            g = G("temp", "Удалить временные файлы (Temp пользователя и Windows)", true);
            g.Temp = true;
        }

        static string BackupFile { get { return Path.Combine(Settings.Dir, "cleanup_backup.txt"); } }
        public static bool HasBackup { get { return File.Exists(BackupFile); } }

        static RegistryKey Hive(string h) { return h == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser; }

        static string ReadValue(string hive, string path, string name)
        {
            try
            {
                using (RegistryKey k = Hive(hive).OpenSubKey(path))
                {
                    if (k == null) return "<none>";
                    object v = k.GetValue(name);
                    return v == null ? "<none>" : Convert.ToString(v);
                }
            }
            catch { return "<none>"; }
        }

        static bool WriteValue(string hive, string path, string name, string value)
        {
            try
            {
                using (RegistryKey k = Hive(hive).CreateSubKey(path))
                {
                    if (k == null) return false;
                    if (value == "<none>") k.DeleteValue(name, false);
                    else k.SetValue(name, int.Parse(value), RegistryValueKind.DWord);
                    return true;
                }
            }
            catch { return false; }
        }

        static string ServiceStart(string name)
        {
            return ReadValue("HKLM", @"SYSTEM\CurrentControlSet\Services\" + name, "Start");
        }

        static bool TaskEnabled(string task, out bool exists)
        {
            string o = Sys.RunCapture("schtasks", "/query /tn \"" + task + "\" /fo csv /nh");
            exists = o.Contains("\"");
            return exists && !o.Contains("Disabled") && !o.Contains("Отключено") && !o.Contains("Отключена");
        }

        public static bool CreateRestorePoint(Action<string> log)
        {
            log(L.T("Создаю точку восстановления системы..."));
            string o = Sys.RunCapture("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" +
                "try { Enable-ComputerRestore -Drive $env:SystemDrive -ErrorAction SilentlyContinue; " +
                "New-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\SystemRestore' -Name SystemRestorePointCreationFrequency -Value 0 -PropertyType DWord -Force | Out-Null; " +
                "Checkpoint-Computer -Description 'GameBoost - before cleanup' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop; 'RP_OK' } catch { 'RP_FAIL ' + $_.Exception.Message }\"");
            bool ok = o.Contains("RP_OK");
            log(ok ? L.T("Точка восстановления создана.") : L.T("Точку восстановления создать не удалось: ") + o.Trim());
            return ok;
        }

        public static void Apply(List<string> groupIds, Action<string> log)
        {
            Directory.CreateDirectory(Settings.Dir);
            List<string> backup = new List<string>();
            if (File.Exists(BackupFile)) backup.AddRange(File.ReadAllLines(BackupFile, Encoding.UTF8));
            HashSet<string> saved = new HashSet<string>(backup, StringComparer.OrdinalIgnoreCase);
            Dictionary<string, bool> savedKeys = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (string l in backup)
            {
                string[] p = l.Split('|');
                if (p.Length >= 4 && p[0] == "REG") savedKeys["REG|" + p[1] + "|" + p[2] + "|" + p[3]] = true;
                if (p.Length >= 2 && (p[0] == "SVC" || p[0] == "TASK")) savedKeys[p[0] + "|" + p[1]] = true;
            }

            foreach (CleanupGroup g in Groups)
            {
                if (!groupIds.Contains(g.Id)) continue;
                log("--- " + L.T(g.Title));
                foreach (string[] r in g.Regs)
                {
                    string key = "REG|" + r[0] + "|" + r[1] + "|" + r[2];
                    if (!savedKeys.ContainsKey(key))
                    {
                        backup.Add(key + "|" + ReadValue(r[0], r[1], r[2]));
                        savedKeys[key] = true;
                    }
                    if (!WriteValue(r[0], r[1], r[2], r[3])) log(L.T("  не удалось изменить: ") + r[1] + "\\" + r[2]);
                }
                foreach (string[] s in g.Svcs)
                {
                    string cur = ServiceStart(s[0]);
                    if (cur == "<none>") continue;
                    string key = "SVC|" + s[0];
                    if (!savedKeys.ContainsKey(key)) { backup.Add(key + "|" + cur); savedKeys[key] = true; }
                    if (WriteValue("HKLM", @"SYSTEM\CurrentControlSet\Services\" + s[0], "Start", s[1]))
                    {
                        string err;
                        Sys.StopService(s[0], out err);
                        log(L.T("  служба ") + s[0] + ": " + (s[1] == "4" ? L.T("отключена") : L.T("вручную")));
                    }
                    else log(L.T("  службу ") + s[0] + L.T(" Windows не дала изменить"));
                }
                foreach (string t in g.Tasks)
                {
                    bool exists;
                    bool en = TaskEnabled(t, out exists);
                    if (!exists) continue;
                    string key = "TASK|" + t;
                    if (!savedKeys.ContainsKey(key)) { backup.Add(key + "|" + (en ? "1" : "0")); savedKeys[key] = true; }
                    if (en)
                    {
                        Sys.RunCapture("schtasks", "/change /tn \"" + t + "\" /disable");
                        log(L.T("  задача отключена: ") + t.Substring(t.LastIndexOf('\\') + 1));
                    }
                }
                foreach (string a in g.Apps)
                {
                    string o = Sys.RunCapture("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" +
                        "$p = Get-AppxPackage -Name '" + a + "'; if ($p) { $p | Remove-AppxPackage -ErrorAction SilentlyContinue; 'REMOVED' }\"");
                    if (o.Contains("REMOVED"))
                    {
                        log(L.T("  удалено приложение: ") + a);
                        if (!saved.Contains("APP|" + a)) { backup.Add("APP|" + a); saved.Add("APP|" + a); }
                    }
                }
                if (g.Temp)
                {
                    long freed = 0;
                    freed += CleanDir(Path.GetTempPath());
                    freed += CleanDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"));
                    log(string.Format(L.T("  удалено временных файлов: {0} МБ"), freed / 1048576));
                }
                File.WriteAllLines(BackupFile, backup.ToArray(), Encoding.UTF8);
            }
            File.WriteAllLines(BackupFile, backup.ToArray(), Encoding.UTF8);
            log(L.T("Готово. Часть изменений (виджеты, Copilot, поиск) применится после перезагрузки."));
        }

        static long CleanDir(string dir)
        {
            long freed = 0;
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    try { long len = new FileInfo(f).Length; File.Delete(f); freed += len; } catch { }
                }
                foreach (string d in Directory.GetDirectories(dir))
                {
                    try
                    {
                        long sub = 0;
                        foreach (string f in Directory.GetFiles(d, "*", SearchOption.AllDirectories))
                        {
                            try { sub += new FileInfo(f).Length; } catch { }
                        }
                        Directory.Delete(d, true);
                        freed += sub;
                    }
                    catch { }
                }
            }
            catch { }
            return freed;
        }

        public static void Restore(Action<string> log)
        {
            if (!File.Exists(BackupFile)) { log(L.T("Откатывать нечего: очистка не применялась.")); return; }
            string[] lines = File.ReadAllLines(BackupFile, Encoding.UTF8);
            List<string> apps = new List<string>();
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string[] p = lines[i].Split('|');
                try
                {
                    if (p[0] == "REG" && p.Length >= 5) WriteValue(p[1], p[2], p[3], p[4]);
                    else if (p[0] == "SVC" && p.Length >= 3)
                    {
                        WriteValue("HKLM", @"SYSTEM\CurrentControlSet\Services\" + p[1], "Start", p[2]);
                        if (p[2] == "2") Sys.StartService(p[1]);
                        log(L.T("  служба ") + p[1] + L.T(" возвращена"));
                    }
                    else if (p[0] == "TASK" && p.Length >= 3 && p[2] == "1")
                    {
                        Sys.RunCapture("schtasks", "/change /tn \"" + p[1] + "\" /enable");
                    }
                    else if (p[0] == "APP" && p.Length >= 2) apps.Add(p[1]);
                }
                catch { }
            }
            File.Delete(BackupFile);
            log(L.T("Откат выполнен: реестр, службы и задачи как были. Перезагрузи ПК."));
            if (apps.Count > 0)
                log(L.T("Удалённые приложения вернуть можно из Microsoft Store: ") + string.Join(", ", apps.ToArray()));
        }
    }

    class MainForm : Form
    {
        Settings st;
        Timer timer;
        NotifyIcon tray;
        Label lblRam, lblGame, lblMode;
        ProgressBar barRam;
        Button btnBoost, btnRestore, btnPurge;
        CheckBox chkAuto, chkTray, chkPurge;
        ComboBox cmbLang;
        NumericUpDown numThreshold;
        CheckedListBox lstApps;
        CheckedListBox lstServices;
        CheckedListBox lstClean;
        bool cleanupRunning = false;
        CheckedListBox lstScan;
        CheckBox chkAutoSafe;
        CheckBox chkAutoBusy;
        NumericUpDown numCpu;
        Label lblScan;
        List<ScanResult> lastScan = new List<ScanResult>();
        bool refreshingServices = false;
        ListBox lstGames;
        ListView lvMem;
        TextBox txtLog, txtGameName;
        bool autoApplied = false;
        DateTime lastPurge = DateTime.MinValue;
        HashSet<int> boostedPids = new HashSet<int>();
        string logFile;
        bool realExit = false;

        bool startHidden;

        public MainForm(bool hidden)
        {
            startHidden = hidden;
            st = Settings.Load();
            try { Directory.CreateDirectory(Settings.Dir); } catch { }
            logFile = Path.Combine(Settings.Dir, "GameBoost_log.txt");
            Text = L.T("GameBoost - ускорение ПК для игр");
            Size = new Size(820, 620);
            MinimumSize = new Size(700, 520);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Color.FromArgb(32, 34, 37);
            ForeColor = Color.Gainsboro;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            BuildUi();

            tray = new NotifyIcon();
            tray.Icon = Icon != null ? Icon : SystemIcons.Application;
            tray.Text = "GameBoost";
            tray.Visible = true;
            ContextMenu cm = new ContextMenu();
            cm.MenuItems.Add(L.T("Открыть"), delegate { ShowFromTray(); });
            cm.MenuItems.Add(L.T("Игровой режим"), delegate { DoBoost(false); });
            cm.MenuItems.Add(L.T("Вернуть как было"), delegate { DoRestore(); });
            cm.MenuItems.Add("-");
            cm.MenuItems.Add(L.T("Удалить GameBoost..."), delegate { StartUninstall(); });
            cm.MenuItems.Add(L.T("Выход"), delegate { realExit = true; Close(); });
            tray.ContextMenu = cm;
            tray.DoubleClick += delegate { ShowFromTray(); };

            timer = new Timer();
            timer.Interval = 5000;
            timer.Tick += delegate { Tick(); };
            timer.Start();

            Log(L.T("GameBoost запущен"));
            RefreshAll();
        }

        // --- UI -------------------------------------------------------------
        Button MakeButton(string text, Color back, int x, int y, int w)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, 38);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.FromArgb(90, 90, 90);
            b.BackColor = back;
            b.ForeColor = Color.White;
            b.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            b.TextAlign = ContentAlignment.MiddleCenter;
            Controls.Add(b);
            return b;
        }

        void BuildUi()
        {
            lblRam = new Label();
            lblRam.Location = new Point(14, 12);
            lblRam.Size = new Size(560, 22);
            Controls.Add(lblRam);

            barRam = new ProgressBar();
            barRam.Location = new Point(14, 36);
            barRam.Size = new Size(560, 14);
            barRam.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(barRam);

            lblGame = new Label();
            lblGame.Location = new Point(14, 56);
            lblGame.Size = new Size(780, 22);
            lblGame.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(lblGame);

            lblMode = new Label();
            lblMode.Location = new Point(590, 12);
            lblMode.Size = new Size(200, 40);
            lblMode.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            lblMode.TextAlign = ContentAlignment.MiddleRight;
            lblMode.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            Controls.Add(lblMode);

            btnBoost = MakeButton(L.T("Игровой режим"), Color.FromArgb(46, 110, 60), 14, 84, 220);
            btnRestore = MakeButton(L.T("Вернуть как было"), Color.FromArgb(110, 70, 46), 244, 84, 200);
            btnPurge = MakeButton(L.T("Очистить память"), Color.FromArgb(50, 80, 120), 454, 84, 190);
            btnBoost.Click += delegate { DoBoost(false); };
            btnRestore.Click += delegate { DoRestore(); };
            btnPurge.Click += delegate { DoPurge(true); };

            chkAuto = new CheckBox();
            chkAuto.Text = L.T("Авто: включать при запуске игры и возвращать после");
            chkAuto.Location = new Point(14, 130);
            chkAuto.Size = new Size(420, 24);
            chkAuto.Checked = st.AutoMode;
            chkAuto.CheckedChanged += delegate { st.AutoMode = chkAuto.Checked; st.Save(); };
            Controls.Add(chkAuto);

            chkTray = new CheckBox();
            chkTray.Text = L.T("Сворачивать в трей");
            chkTray.Location = new Point(440, 130);
            chkTray.Size = new Size(190, 24);
            chkTray.Checked = st.MinimizeToTray;
            chkTray.CheckedChanged += delegate { st.MinimizeToTray = chkTray.Checked; st.Save(); };
            Controls.Add(chkTray);

            cmbLang = new ComboBox();
            cmbLang.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbLang.Location = new Point(640, 130);
            cmbLang.Size = new Size(150, 24);
            cmbLang.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            for (int li = 0; li < L.Codes.Length; li++) cmbLang.Items.Add(L.Names[li]);
            cmbLang.SelectedIndex = Math.Max(0, Array.IndexOf(L.Codes, L.Current));
            cmbLang.SelectedIndexChanged += delegate
            {
                string code = L.Codes[cmbLang.SelectedIndex];
                if (code == L.Current) return;
                st.Language = code;
                st.Save();
                realExit = true;
                if (autoApplied || st.StateSaved || st.StoppedServices.Count > 0) RestoreSystem(false);
                tray.Visible = false;
                Program.Restart();
            };
            Controls.Add(cmbLang);

            chkPurge = new CheckBox();
            chkPurge.Text = L.T("Во время игры чистить память, если свободно меньше (МБ):");
            chkPurge.Location = new Point(14, 156);
            chkPurge.Size = new Size(440, 24);
            chkPurge.Checked = st.AutoPurge;
            chkPurge.CheckedChanged += delegate { st.AutoPurge = chkPurge.Checked; st.Save(); };
            Controls.Add(chkPurge);

            numThreshold = new NumericUpDown();
            numThreshold.Location = new Point(460, 156);
            numThreshold.Size = new Size(90, 24);
            numThreshold.Minimum = 256;
            numThreshold.Maximum = 16384;
            numThreshold.Increment = 256;
            numThreshold.Value = Math.Max(256, Math.Min(16384, st.FreeThresholdMb));
            numThreshold.ValueChanged += delegate { st.FreeThresholdMb = (int)numThreshold.Value; st.Save(); };
            Controls.Add(numThreshold);

            TabControl tabs = new TabControl();
            tabs.Location = new Point(14, 188);
            tabs.Size = new Size(776, 380);
            tabs.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(tabs);

            // tab: background apps
            TabPage tApps = new TabPage(L.T("Фоновые программы"));
            tApps.BackColor = BackColor;
            Label la = new Label();
            la.Text = L.T("Отметь, что закрывать в игровом режиме (перед закрытием будет вопрос):");
            la.Dock = DockStyle.Top;
            la.Height = 24;
            lstApps = new CheckedListBox();
            lstApps.Dock = DockStyle.Fill;
            lstApps.CheckOnClick = true;
            lstApps.BackColor = Color.FromArgb(24, 26, 28);
            lstApps.ForeColor = Color.Gainsboro;
            lstApps.ItemCheck += OnAppCheck;
            Button bCloseNow = new Button();
            bCloseNow.Text = L.T("Закрыть отмеченные сейчас");
            bCloseNow.Dock = DockStyle.Bottom;
            bCloseNow.Height = 34;
            bCloseNow.FlatStyle = FlatStyle.Flat;
            bCloseNow.Click += delegate { CloseCheckedApps(true); };
            tApps.Controls.Add(lstApps);
            tApps.Controls.Add(la);
            tApps.Controls.Add(bCloseNow);
            tabs.TabPages.Add(tApps);

            // tab: background scanner
            TabPage tScan = new TabPage(L.T("Сканер фона"));
            tScan.BackColor = BackColor;
            Panel ps = new Panel();
            ps.Dock = DockStyle.Top;
            ps.Height = 120;
            Button bScan = new Button();
            bScan.Text = L.T("Найти, что тормозит");
            bScan.Location = new Point(4, 4);
            bScan.Size = new Size(200, 30);
            bScan.FlatStyle = FlatStyle.Flat;
            bScan.Click += delegate { RunScan(); };
            lblScan = new Label();
            lblScan.Location = new Point(212, 9);
            lblScan.Size = new Size(540, 22);
            lblScan.Text = L.T("Ищет всё, что грузит процессор от порога (по умолчанию 1%) или занимает много памяти.");
            chkAutoSafe = new CheckBox();
            chkAutoSafe.Text = L.T("В игровом режиме сам закрывать безопасные (обновляторы, лаунчеры, синхронизация, телеметрия, фон Windows)");
            chkAutoSafe.Location = new Point(4, 38);
            chkAutoSafe.Size = new Size(760, 24);
            chkAutoSafe.Checked = st.AutoCloseSafe;
            chkAutoSafe.CheckedChanged += delegate { st.AutoCloseSafe = chkAutoSafe.Checked; st.Save(); };
            chkAutoBusy = new CheckBox();
            chkAutoBusy.Text = L.T("В игровом режиме сам закрывать любые фоновые процессы без окна, которые грузят ЦП от:");
            chkAutoBusy.Location = new Point(4, 64);
            chkAutoBusy.Size = new Size(620, 24);
            chkAutoBusy.Checked = st.AutoCloseBusy;
            chkAutoBusy.CheckedChanged += delegate { st.AutoCloseBusy = chkAutoBusy.Checked; st.Save(); };
            numCpu = new NumericUpDown();
            numCpu.Location = new Point(630, 64);
            numCpu.Size = new Size(70, 24);
            numCpu.DecimalPlaces = 1;
            numCpu.Minimum = 0.1m;
            numCpu.Maximum = 50m;
            numCpu.Increment = 0.5m;
            numCpu.Value = (decimal)Math.Max(0.1, Math.Min(50.0, st.CpuThreshold));
            numCpu.ValueChanged += delegate { st.CpuThreshold = (double)numCpu.Value; st.Save(); };
            Label lpct = new Label();
            lpct.Text = "%";
            lpct.Location = new Point(704, 67);
            lpct.Size = new Size(30, 20);
            Label lhint = new Label();
            lhint.Text = L.T("Программы с окнами (браузер, FL Studio...) сами не закрываются - только если отметить их в списке.");
            lhint.Location = new Point(4, 92);
            lhint.Size = new Size(760, 22);
            lhint.ForeColor = Color.Silver;
            ps.Controls.Add(bScan);
            ps.Controls.Add(lblScan);
            ps.Controls.Add(chkAutoSafe);
            ps.Controls.Add(chkAutoBusy);
            ps.Controls.Add(numCpu);
            ps.Controls.Add(lpct);
            ps.Controls.Add(lhint);
            lstScan = new CheckedListBox();
            lstScan.Dock = DockStyle.Fill;
            lstScan.CheckOnClick = true;
            lstScan.BackColor = Color.FromArgb(24, 26, 28);
            lstScan.ForeColor = Color.Gainsboro;
            Panel pb = new Panel();
            pb.Dock = DockStyle.Bottom;
            pb.Height = 38;
            Button bKill = new Button();
            bKill.Text = L.T("Закрыть отмеченные");
            bKill.Location = new Point(4, 4);
            bKill.Size = new Size(200, 30);
            bKill.FlatStyle = FlatStyle.Flat;
            bKill.Click += delegate { CloseScanChecked(); };
            Button bToMode = new Button();
            bToMode.Text = L.T("Закрывать отмеченные в игровом режиме");
            bToMode.Location = new Point(212, 4);
            bToMode.Size = new Size(300, 30);
            bToMode.FlatStyle = FlatStyle.Flat;
            bToMode.Click += delegate { AddScanToCloseList(); };
            pb.Controls.Add(bKill);
            pb.Controls.Add(bToMode);
            tScan.Controls.Add(lstScan);
            tScan.Controls.Add(ps);
            tScan.Controls.Add(pb);
            tabs.TabPages.Add(tScan);

            // tab: windows clean-up ("like a new system")
            TabPage tClean = new TabPage(L.T("Очистка Windows"));
            tClean.BackColor = BackColor;
            Label lc = new Label();
            lc.Text = L.T("Навсегда убирает мусор Windows. Сначала создаётся точка восстановления, а все изменения записываются - кнопка «Откатить» вернёт как было. Защитник, обновления, Магазин, Xbox, драйверы не трогаются.");
            lc.Dock = DockStyle.Top;
            lc.Height = 44;
            lstClean = new CheckedListBox();
            lstClean.Dock = DockStyle.Fill;
            lstClean.CheckOnClick = true;
            lstClean.BackColor = Color.FromArgb(24, 26, 28);
            lstClean.ForeColor = Color.Gainsboro;
            lstClean.HorizontalScrollbar = true;
            foreach (CleanupGroup cg in Cleanup.Groups)
            {
                int ci = lstClean.Items.Add(L.T(cg.Title));
                if (cg.Default) lstClean.SetItemChecked(ci, true);
            }
            Panel pc = new Panel();
            pc.Dock = DockStyle.Bottom;
            pc.Height = 40;
            Button bApplyClean = new Button();
            bApplyClean.Text = L.T("Очистить систему");
            bApplyClean.Location = new Point(4, 5);
            bApplyClean.Size = new Size(220, 30);
            bApplyClean.FlatStyle = FlatStyle.Flat;
            bApplyClean.BackColor = Color.FromArgb(46, 110, 60);
            bApplyClean.Click += delegate { RunCleanup(); };
            Button bUndoClean = new Button();
            bUndoClean.Text = L.T("Откатить очистку");
            bUndoClean.Location = new Point(232, 5);
            bUndoClean.Size = new Size(200, 30);
            bUndoClean.FlatStyle = FlatStyle.Flat;
            bUndoClean.BackColor = Color.FromArgb(110, 70, 46);
            bUndoClean.Click += delegate { UndoCleanup(); };
            pc.Controls.Add(bApplyClean);
            pc.Controls.Add(bUndoClean);
            tClean.Controls.Add(lstClean);
            tClean.Controls.Add(lc);
            tClean.Controls.Add(pc);
            tabs.TabPages.Add(tClean);

            // tab: windows services
            TabPage tSvc = new TabPage(L.T("Службы Windows"));
            tSvc.BackColor = BackColor;
            Label ls = new Label();
            ls.Text = L.T("Отмеченные службы останавливаются на время игры и запускаются снова после (тип запуска не меняется):");
            ls.Dock = DockStyle.Top;
            ls.Height = 40;
            lstServices = new CheckedListBox();
            lstServices.Dock = DockStyle.Fill;
            lstServices.CheckOnClick = true;
            lstServices.BackColor = Color.FromArgb(24, 26, 28);
            lstServices.ForeColor = Color.Gainsboro;
            lstServices.ItemCheck += OnServiceCheck;
            tSvc.Controls.Add(lstServices);
            tSvc.Controls.Add(ls);
            tabs.TabPages.Add(tSvc);

            // tab: games
            TabPage tGames = new TabPage(L.T("Игры"));
            tGames.BackColor = BackColor;
            Label lg = new Label();
            lg.Text = L.T("Игры находятся сами (Steam, Epic, GOG, Riot, EA, Ubisoft, Xbox...). Если игра не видна - добавь имя её .exe:");
            lg.Dock = DockStyle.Top;
            lg.Height = 40;
            lstGames = new ListBox();
            lstGames.Dock = DockStyle.Fill;
            lstGames.BackColor = Color.FromArgb(24, 26, 28);
            lstGames.ForeColor = Color.Gainsboro;
            Panel pg = new Panel();
            pg.Dock = DockStyle.Bottom;
            pg.Height = 40;
            txtGameName = new TextBox();
            txtGameName.Location = new Point(4, 8);
            txtGameName.Size = new Size(220, 24);
            Button bAdd = new Button();
            bAdd.Text = L.T("Добавить игру");
            bAdd.Location = new Point(232, 6);
            bAdd.Size = new Size(140, 28);
            bAdd.FlatStyle = FlatStyle.Flat;
            bAdd.Click += delegate { AddGame(); };
            Button bIgnore = new Button();
            bIgnore.Text = L.T("Это не игра");
            bIgnore.Location = new Point(380, 6);
            bIgnore.Size = new Size(130, 28);
            bIgnore.FlatStyle = FlatStyle.Flat;
            bIgnore.Click += delegate { IgnoreSelectedGame(); };
            Button bRemove = new Button();
            bRemove.Text = L.T("Убрать из своих");
            bRemove.Location = new Point(518, 6);
            bRemove.Size = new Size(150, 28);
            bRemove.FlatStyle = FlatStyle.Flat;
            bRemove.Click += delegate { RemoveCustomGame(); };
            pg.Controls.Add(txtGameName);
            pg.Controls.Add(bAdd);
            pg.Controls.Add(bIgnore);
            pg.Controls.Add(bRemove);
            tGames.Controls.Add(lstGames);
            tGames.Controls.Add(lg);
            tGames.Controls.Add(pg);
            tabs.TabPages.Add(tGames);

            // tab: memory
            TabPage tMem = new TabPage(L.T("Что ест память"));
            tMem.BackColor = BackColor;
            lvMem = new ListView();
            lvMem.Dock = DockStyle.Fill;
            lvMem.View = View.Details;
            lvMem.FullRowSelect = true;
            lvMem.BackColor = Color.FromArgb(24, 26, 28);
            lvMem.ForeColor = Color.Gainsboro;
            lvMem.Columns.Add("Программа", 300);
            lvMem.Columns.Add(L.T("Процессов"), 90);
            lvMem.Columns.Add(L.T("Память, МБ"), 120);
            Button bRef = new Button();
            bRef.Text = L.T("Обновить");
            bRef.Dock = DockStyle.Bottom;
            bRef.Height = 32;
            bRef.FlatStyle = FlatStyle.Flat;
            bRef.Click += delegate { RefreshAll(); };
            tMem.Controls.Add(lvMem);
            tMem.Controls.Add(bRef);
            tabs.TabPages.Add(tMem);

            // tab: log
            TabPage tLog = new TabPage(L.T("Журнал"));
            tLog.BackColor = BackColor;
            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.Dock = DockStyle.Fill;
            txtLog.BackColor = Color.FromArgb(24, 26, 28);
            txtLog.ForeColor = Color.Gainsboro;
            Button bLogDir = new Button();
            bLogDir.Text = L.T("Открыть папку журнала и настроек");
            bLogDir.Dock = DockStyle.Bottom;
            bLogDir.Height = 32;
            bLogDir.FlatStyle = FlatStyle.Flat;
            bLogDir.Click += delegate { try { Process.Start("explorer.exe", "\"" + Settings.Dir + "\""); } catch { } };
            Button bUninstall = new Button();
            bUninstall.Text = L.T("Удалить GameBoost с компьютера");
            bUninstall.Dock = DockStyle.Bottom;
            bUninstall.Height = 32;
            bUninstall.FlatStyle = FlatStyle.Flat;
            bUninstall.ForeColor = Color.FromArgb(230, 140, 120);
            bUninstall.Click += delegate { StartUninstall(); };
            tLog.Controls.Add(txtLog);
            tLog.Controls.Add(bLogDir);
            tLog.Controls.Add(bUninstall);
            tabs.TabPages.Add(tLog);

            Resize += delegate
            {
                if (WindowState == FormWindowState.Minimized && st.MinimizeToTray && tray != null)
                {
                    Hide();
                    tray.ShowBalloonTip(2000, "GameBoost", L.T("Работаю в трее. Двойной клик - открыть."), ToolTipIcon.Info);
                }
            };
        }

        // started with /tray (autostart): live in the tray without showing the window
        protected override void SetVisibleCore(bool value)
        {
            if (startHidden)
            {
                startHidden = false;
                if (!IsHandleCreated) CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        void StartUninstall()
        {
            DialogResult r = MessageBox.Show(this,
                L.T("Удалить GameBoost с компьютера?\n\nВсе изменения программы будут возвращены."),
                L.T("Удаление GameBoost"), MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            RestoreSystem(false);
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, "/uninstall /quiet");
                psi.WorkingDirectory = Path.GetTempPath();
                Process.Start(psi);
            }
            catch { }
            realExit = true;
            tray.Visible = false;
            Application.Exit();
        }

        void ShowFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!realExit && st.MinimizeToTray && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                tray.ShowBalloonTip(2000, "GameBoost", L.T("Продолжаю работать в трее. Выход - через значок в трее."), ToolTipIcon.Info);
                return;
            }
            // on exit everything goes back (services, power plan, Game Bar)
            if (autoApplied || st.StateSaved || st.StoppedServices.Count > 0) RestoreSystem(false);
            tray.Visible = false;
            Log(L.T("GameBoost закрыт"));
            base.OnFormClosing(e);
        }

        // --- log --------------------------------------------------------------
        void LogSafe(string msg)
        {
            if (InvokeRequired) { try { BeginInvoke(new Action<string>(Log), msg); } catch { } }
            else Log(msg);
        }

        void RunCleanup()
        {
            if (cleanupRunning) return;
            List<string> ids = new List<string>();
            for (int i = 0; i < lstClean.Items.Count; i++)
                if (lstClean.GetItemChecked(i)) ids.Add(Cleanup.Groups[i].Id);
            if (ids.Count == 0) return;
            DialogResult r = MessageBox.Show(this,
                L.T("Очистить Windows?\n\nСначала будет создана точка восстановления. Все изменения реестра, служб и задач можно откатить кнопкой «Откатить очистку».\nУдалённые встроенные приложения возвращаются только из Microsoft Store.\n\nПосле очистки перезагрузи ПК."),
                L.T("GameBoost - очистка"), MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            cleanupRunning = true;
            Log(L.T("=== Очистка Windows ==="));
            System.Threading.Thread th = new System.Threading.Thread(delegate ()
            {
                try
                {
                    bool rp = Cleanup.CreateRestorePoint(LogSafe);
                    bool go = rp;
                    if (!rp)
                    {
                        go = (bool)Invoke(new Func<bool>(delegate ()
                        {
                            return MessageBox.Show(this,
                                L.T("Точку восстановления создать не удалось (подробности в журнале).\nВсё равно продолжить? Откат через кнопку «Откатить очистку» всё равно будет работать."),
                                "GameBoost", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
                        }));
                    }
                    if (go) Cleanup.Apply(ids, LogSafe);
                    else LogSafe(L.T("Очистка отменена."));
                }
                catch (Exception ex) { LogSafe(L.T("Ошибка очистки: ") + ex.Message); }
                finally
                {
                    cleanupRunning = false;
                    try { BeginInvoke(new Action(delegate { RefreshAll(); MessageBox.Show(this, L.T("Очистка завершена. Подробности на вкладке «Журнал». Перезагрузи ПК."), "GameBoost"); })); } catch { }
                }
            });
            th.IsBackground = true;
            th.Start();
        }

        void UndoCleanup()
        {
            if (cleanupRunning) return;
            if (!Cleanup.HasBackup) { MessageBox.Show(this, L.T("Откатывать нечего: очистка не применялась."), "GameBoost"); return; }
            if (MessageBox.Show(this, L.T("Вернуть все изменения очистки?"), "GameBoost", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Log(L.T("=== Откат очистки ==="));
            Cleanup.Restore(Log);
            MessageBox.Show(this, L.T("Откат выполнен. Перезагрузи ПК."), "GameBoost");
        }

        void Log(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + msg;
            try
            {
                if (txtLog != null)
                {
                    txtLog.AppendText(line + Environment.NewLine);
                }
                File.AppendAllText(logFile, DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        // --- periodic ---------------------------------------------------------
        bool refreshingApps = false;

        void RefreshAll()
        {
            Dictionary<string, ProcInfo> snap = Sys.Snapshot();
            UpdateRam();
            List<ProcInfo> games = FindGames(snap);
            UpdateGames(games);
            UpdateApps(snap, games);
            UpdateMemList(snap);
            UpdateServices();
        }

        void Tick()
        {
            try
            {
                Dictionary<string, ProcInfo> snap = Sys.Snapshot();
                UpdateRam();
                List<ProcInfo> games = FindGames(snap);
                UpdateGames(games);
                if (Visible) UpdateApps(snap, games);

                if (games.Count > 0)
                {
                    if (st.AutoMode && !autoApplied)
                    {
                        Log(L.T("Запущена игра: ") + games[0].Name + L.T(" - включаю игровой режим (авто)"));
                        CloseSafeBackground(games);
                        ApplySystem();
                        autoApplied = true;
                    }
                    BoostGames(games);
                    if (st.AutoPurge)
                    {
                        double total, free;
                        Native.GetRam(out total, out free);
                        if (free * 1024 < st.FreeThresholdMb && (DateTime.Now - lastPurge).TotalSeconds >= 60)
                        {
                            Log(string.Format(L.T("Мало свободной памяти ({0:0.0} ГБ) - очищаю резервную"), free));
                            DoPurge(false);
                        }
                    }
                }
                else if (autoApplied)
                {
                    Log(L.T("Игры закрыты - возвращаю настройки (авто)"));
                    RestoreSystem(false);
                    autoApplied = false;
                    boostedPids.Clear();
                }
            }
            catch (Exception e) { Log(L.T("Ошибка: ") + e.Message); }
        }

        void UpdateRam()
        {
            double total, free;
            Native.GetRam(out total, out free);
            double used = total - free;
            lblRam.Text = string.Format(L.T("Память: занято {0:0.0} ГБ из {1:0.0} ГБ, свободно {2:0.0} ГБ"), used, total, free);
            barRam.Value = total > 0 ? Math.Max(0, Math.Min(100, (int)(used * 100 / total))) : 0;
            bool modeOn = autoApplied || st.StateSaved;
            lblMode.Text = modeOn ? L.T("Игровой режим: ВКЛ") : L.T("Игровой режим: выкл");
            lblMode.ForeColor = modeOn ? Color.FromArgb(110, 200, 110) : Color.Silver;
        }

        List<ProcInfo> FindGames(Dictionary<string, ProcInfo> snap)
        {
            List<ProcInfo> games = new List<ProcInfo>();
            foreach (ProcInfo pi in snap.Values)
            {
                if (Sys.LooksLikeGame(pi.Name, pi.Path, pi.Bytes, st)) games.Add(pi);
            }
            games.Sort(delegate (ProcInfo a, ProcInfo b) { return b.Bytes.CompareTo(a.Bytes); });
            return games;
        }

        void UpdateGames(List<ProcInfo> games)
        {
            if (games.Count == 0) lblGame.Text = L.T("Игры не запущены");
            else
            {
                List<string> names = new List<string>();
                foreach (ProcInfo g in games) names.Add(g.Name);
                lblGame.Text = L.T("Запущена игра: ") + string.Join(", ", names.ToArray());
            }
            object sel = lstGames.SelectedItem;
            lstGames.BeginUpdate();
            lstGames.Items.Clear();
            foreach (ProcInfo g in games)
                lstGames.Items.Add(string.Format(L.T("{0}  -  {1} МБ  (запущена)"), g.Name, g.Bytes / 1048576));
            foreach (string c in st.CustomGames)
                lstGames.Items.Add(c + L.T("  (свой список)"));
            foreach (string c in st.IgnoreGames)
                lstGames.Items.Add(c + L.T("  (не игра)"));
            if (sel != null && lstGames.Items.Contains(sel)) lstGames.SelectedItem = sel;
            lstGames.EndUpdate();
        }

        void UpdateApps(Dictionary<string, ProcInfo> snap, List<ProcInfo> games)
        {
            HashSet<string> gameNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProcInfo g in games) gameNames.Add(g.Name);
            List<ProcInfo> apps = new List<ProcInfo>();
            foreach (ProcInfo pi in snap.Values)
            {
                if (Sys.Protected.Contains(pi.Name) || gameNames.Contains(pi.Name)) continue;
                bool listed = st.CloseList.Contains(pi.Name, StringComparer.OrdinalIgnoreCase);
                if (!pi.HasWindow && !listed) continue;
                if (pi.Path != null && pi.Path.ToLowerInvariant().Contains("\\windows\\") && !listed) continue;
                apps.Add(pi);
            }
            apps.Sort(delegate (ProcInfo a, ProcInfo b) { return b.Bytes.CompareTo(a.Bytes); });

            refreshingApps = true;
            lstApps.BeginUpdate();
            int top = lstApps.TopIndex;
            lstApps.Items.Clear();
            foreach (ProcInfo a in apps)
            {
                string label = string.Format(L.T("{0}  -  {1} МБ"), a.Name, a.Bytes / 1048576);
                int idx = lstApps.Items.Add(label);
                if (st.CloseList.Contains(a.Name, StringComparer.OrdinalIgnoreCase)) lstApps.SetItemChecked(idx, true);
            }
            if (top < lstApps.Items.Count) lstApps.TopIndex = top;
            lstApps.EndUpdate();
            refreshingApps = false;
        }

        static string NameFromLabel(string label)
        {
            int i = label.IndexOf("  -  ", StringComparison.Ordinal);
            if (i < 0) i = label.IndexOf("  (", StringComparison.Ordinal);
            return i >= 0 ? label.Substring(0, i) : label;
        }

        void OnAppCheck(object sender, ItemCheckEventArgs e)
        {
            if (refreshingApps) return;
            string name = NameFromLabel(Convert.ToString(lstApps.Items[e.Index]));
            st.CloseList.RemoveAll(delegate (string s) { return string.Equals(s, name, StringComparison.OrdinalIgnoreCase); });
            if (e.NewValue == CheckState.Checked) st.CloseList.Add(name);
            st.Save();
        }

        void UpdateMemList(Dictionary<string, ProcInfo> snap)
        {
            List<ProcInfo> all = new List<ProcInfo>(snap.Values);
            all.Sort(delegate (ProcInfo a, ProcInfo b) { return b.Bytes.CompareTo(a.Bytes); });
            lvMem.BeginUpdate();
            lvMem.Items.Clear();
            int n = 0;
            foreach (ProcInfo pi in all)
            {
                if (n++ >= 30) break;
                ListViewItem it = new ListViewItem(pi.Name);
                it.SubItems.Add(pi.Count.ToString());
                it.SubItems.Add((pi.Bytes / 1048576).ToString());
                lvMem.Items.Add(it);
            }
            lvMem.EndUpdate();
            StringBuilder sb = new StringBuilder(L.T("Топ памяти: "));
            for (int i = 0; i < Math.Min(10, all.Count); i++)
                sb.Append(all[i].Name).Append(" ").Append(all[i].Bytes / 1048576).Append(L.T(" МБ; "));
            Log(sb.ToString());
        }

        void UpdateServices()
        {
            refreshingServices = true;
            lstServices.BeginUpdate();
            lstServices.Items.Clear();
            foreach (string[] sv in Sys.ServiceCatalog)
            {
                string status = Sys.ServiceStatus(sv[0]);
                int idx = lstServices.Items.Add(sv[0] + "  -  " + L.T(sv[1]) + "  [" + status + "]");
                if (st.ServiceList.Contains(sv[0], StringComparer.OrdinalIgnoreCase)) lstServices.SetItemChecked(idx, true);
            }
            lstServices.EndUpdate();
            refreshingServices = false;
        }

        void OnServiceCheck(object sender, ItemCheckEventArgs e)
        {
            if (refreshingServices) return;
            string name = NameFromLabel(Convert.ToString(lstServices.Items[e.Index]));
            st.ServiceList.RemoveAll(delegate (string s) { return string.Equals(s, name, StringComparison.OrdinalIgnoreCase); });
            if (e.NewValue == CheckState.Checked) st.ServiceList.Add(name);
            st.Save();
        }

        void StopGameServices()
        {
            Cursor old = Cursor.Current;
            Cursor.Current = Cursors.WaitCursor;
            foreach (string name in st.ServiceList)
            {
                string err;
                if (Sys.StopService(name, out err))
                {
                    if (!st.StoppedServices.Contains(name, StringComparer.OrdinalIgnoreCase)) st.StoppedServices.Add(name);
                    Log(L.T("Служба остановлена на время игры: ") + name);
                }
                else if (err != null) Log(L.T("Службу ") + name + L.T(" остановить не удалось: ") + err);
            }
            st.Save();
            Cursor.Current = old;
        }

        void StartGameServices()
        {
            foreach (string name in st.StoppedServices)
            {
                Sys.StartService(name);
                Log(L.T("Служба снова запущена: ") + name);
            }
            st.StoppedServices.Clear();
            st.Save();
        }

        // --- actions ------------------------------------------------------------
        void SaveStateOnce()
        {
            if (st.StateSaved) return;
            st.SavedPowerPlan = Sys.ActivePowerPlan();
            st.SavedDvr = Sys.ReadDword(Sys.KeyDvr, "GameDVR_Enabled");
            st.SavedCapture = Sys.ReadDword(Sys.KeyCapture, "AppCaptureEnabled");
            st.SavedGameMode = Sys.ReadDword(Sys.KeyGameBar, "AutoGameModeEnabled");
            st.StateSaved = true;
            st.Save();
        }

        void ApplySystem()
        {
            SaveStateOnce();
            string plan = Sys.SetFastPowerPlan();
            Log(L.T("Схема питания: ") + plan);
            Sys.WriteDword(Sys.KeyDvr, "GameDVR_Enabled", "0");
            Sys.WriteDword(Sys.KeyCapture, "AppCaptureEnabled", "0");
            Sys.WriteDword(Sys.KeyGameBar, "AutoGameModeEnabled", "1");
            Log(L.T("Фоновая запись Xbox Game Bar выключена, игровой режим Windows включён"));
            StopGameServices();
            DoPurge(false);
            UpdateRam();
        }

        void DoBoost(bool silent)
        {
            Log(L.T("=== Игровой режим ==="));
            double t0, f0;
            Native.GetRam(out t0, out f0);
            CloseCheckedApps(!silent);
            Dictionary<string, ProcInfo> snap0 = Sys.Snapshot();
            CloseSafeBackground(FindGames(snap0));
            ApplySystem();
            Dictionary<string, ProcInfo> snap = Sys.Snapshot();
            BoostGames(FindGames(snap));
            double t1, f1;
            Native.GetRam(out t1, out f1);
            Log(string.Format(L.T("Свободно памяти: было {0:0.0} ГБ, стало {1:0.0} ГБ"), f0, f1));
            RefreshAll();
        }

        void RunScan()
        {
            Cursor old = Cursor.Current;
            Cursor.Current = Cursors.WaitCursor;
            lblScan.Text = L.T("Сканирую (2 секунды)...");
            lblScan.Refresh();
            Dictionary<string, ProcInfo> snap = Sys.Snapshot();
            lastScan = Scanner.Scan(st, FindGames(snap), false);
            lstScan.BeginUpdate();
            lstScan.Items.Clear();
            int rec = 0;
            foreach (ScanResult r in lastScan)
            {
                string line = string.Format(L.T("{0}  -  {1}  |  {2}  |  ЦП {3:0.0}%  |  {4} МБ{5}"),
                    r.Name, L.T(r.Title), L.T(r.Category), r.Cpu, r.Mb, r.Safe ? L.T("  |  безопасно закрыть") : "");
                int idx = lstScan.Items.Add(line);
                if (r.Recommended) { lstScan.SetItemChecked(idx, true); rec++; }
            }
            lstScan.EndUpdate();
            lblScan.Text = lastScan.Count == 0 ? L.T("Ничего лишнего не найдено.") :
                string.Format(L.T("Найдено: {0}, рекомендую закрыть: {1} (отмечены)."), lastScan.Count, rec);
            Log(L.T("Сканер: найдено ") + lastScan.Count + L.T(", рекомендовано закрыть ") + rec);
            Cursor.Current = old;
        }

        void CloseScanChecked()
        {
            List<string> names = new List<string>();
            foreach (object o in lstScan.CheckedItems) names.Add(NameFromLabel(Convert.ToString(o)));
            if (names.Count == 0) return;
            DialogResult r = MessageBox.Show(this,
                L.T("Закрыть эти процессы?\n\n") + string.Join("\n", names.ToArray()) +
                L.T("\n\nВ программах с открытыми файлами несохранённая работа пропадёт."),
                "GameBoost", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            foreach (string n in names) { Scanner.Close(n); Log(L.T("Закрыто (сканер): ") + n); }
            RunScan();
        }

        void AddScanToCloseList()
        {
            int added = 0;
            foreach (object o in lstScan.CheckedItems)
            {
                string n = NameFromLabel(Convert.ToString(o));
                if (!st.CloseList.Contains(n, StringComparer.OrdinalIgnoreCase)) { st.CloseList.Add(n); added++; }
            }
            st.Save();
            Log(L.T("Добавлено в список закрытия игрового режима: ") + added);
            MessageBox.Show(this, L.T("Добавлено: ") + added + L.T(". Они будут закрываться при включении игрового режима."), "GameBoost");
            RefreshAll();
        }

        // game mode: close known safe background software (no user work in it)
        void CloseSafeBackground(List<ProcInfo> games)
        {
            if (!st.AutoCloseSafe && !st.AutoCloseBusy) return;
            List<ScanResult> found = Scanner.Scan(st, games, true);
            foreach (ScanResult r in found)
            {
                Scanner.Close(r.Name);
                Log(string.Format(L.T("Закрыт фоновый процесс: {0} ({1}, ЦП {2:0.0}%)"), r.Name, L.T(r.Title), r.Cpu));
            }
        }

        void CloseCheckedApps(bool ask)
        {
            List<string> names = new List<string>();
            foreach (object o in lstApps.CheckedItems) names.Add(NameFromLabel(Convert.ToString(o)));
            if (names.Count == 0) return;
            if (ask)
            {
                DialogResult r = MessageBox.Show(this,
                    L.T("Закрыть эти программы?\n\n") + string.Join("\n", names.ToArray()) +
                    L.T("\n\nНесохранённая работа в них пропадёт."),
                    "GameBoost", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }
            foreach (string n in names)
            {
                if (Sys.Protected.Contains(n)) continue;
                Process[] ps = Process.GetProcessesByName(n);
                foreach (Process p in ps) { try { p.CloseMainWindow(); } catch { } }
                System.Threading.Thread.Sleep(800);
                ps = Process.GetProcessesByName(n);
                foreach (Process p in ps) { try { p.Kill(); } catch { } finally { p.Dispose(); } }
                Log(L.T("Закрыто: ") + n);
            }
        }

        void BoostGames(List<ProcInfo> games)
        {
            foreach (ProcInfo g in games)
            {
                foreach (int pid in g.Pids)
                {
                    if (boostedPids.Contains(pid)) continue;
                    try
                    {
                        using (Process p = Process.GetProcessById(pid))
                        {
                            if (p.PriorityClass != ProcessPriorityClass.High && p.PriorityClass != ProcessPriorityClass.RealTime)
                                p.PriorityClass = ProcessPriorityClass.High;
                        }
                        Log(L.T("Высокий приоритет: ") + g.Name);
                    }
                    catch (Exception e) { Log(L.T("Приоритет для ") + g.Name + L.T(" не изменён: ") + e.Message); }
                    boostedPids.Add(pid);
                }
            }
        }

        void DoPurge(bool manual)
        {
            double t0, f0;
            Native.GetRam(out t0, out f0);
            int rc = Native.PurgeStandbyList();
            lastPurge = DateTime.Now;
            double t1, f1;
            Native.GetRam(out t1, out f1);
            if (rc == 0) Log(string.Format(L.T("Резервная память очищена: свободно {0:0.0} -> {1:0.0} ГБ"), f0, f1));
            else Log(L.T("Очистить резервную память не удалось (код ") + rc + L.T("). Нужны права администратора."));
            if (manual) UpdateRam();
        }

        void RestoreSystem(bool verbose)
        {
            if (st.StoppedServices.Count > 0) StartGameServices();
            if (!st.StateSaved)
            {
                if (verbose) Log(L.T("Нечего возвращать: игровой режим не включался"));
                return;
            }
            if (!string.IsNullOrEmpty(st.SavedPowerPlan)) Sys.RunCapture("powercfg", "/setactive " + st.SavedPowerPlan);
            Sys.WriteDword(Sys.KeyDvr, "GameDVR_Enabled", st.SavedDvr);
            Sys.WriteDword(Sys.KeyCapture, "AppCaptureEnabled", st.SavedCapture);
            Sys.WriteDword(Sys.KeyGameBar, "AutoGameModeEnabled", st.SavedGameMode);
            st.StateSaved = false;
            st.Save();
            Log(L.T("Настройки возвращены: схема питания и Xbox Game Bar как были"));
            UpdateRam();
        }

        void DoRestore()
        {
            Log(L.T("=== Вернуть как было ==="));
            RestoreSystem(true);
            autoApplied = false;
        }

        void AddGame()
        {
            string n = txtGameName.Text.Trim();
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
            if (n.Length == 0) return;
            if (!st.CustomGames.Contains(n, StringComparer.OrdinalIgnoreCase)) st.CustomGames.Add(n);
            st.IgnoreGames.RemoveAll(delegate (string s) { return string.Equals(s, n, StringComparison.OrdinalIgnoreCase); });
            st.Save();
            txtGameName.Text = "";
            Log(L.T("Добавлена игра: ") + n);
            RefreshAll();
        }

        void IgnoreSelectedGame()
        {
            if (lstGames.SelectedItem == null) return;
            string n = NameFromLabel(Convert.ToString(lstGames.SelectedItem));
            if (!st.IgnoreGames.Contains(n, StringComparer.OrdinalIgnoreCase)) st.IgnoreGames.Add(n);
            st.CustomGames.RemoveAll(delegate (string s) { return string.Equals(s, n, StringComparison.OrdinalIgnoreCase); });
            st.Save();
            Log(L.T("Не считать игрой: ") + n);
            RefreshAll();
        }

        void RemoveCustomGame()
        {
            if (lstGames.SelectedItem == null) return;
            string n = NameFromLabel(Convert.ToString(lstGames.SelectedItem));
            st.CustomGames.RemoveAll(delegate (string s) { return string.Equals(s, n, StringComparison.OrdinalIgnoreCase); });
            st.IgnoreGames.RemoveAll(delegate (string s) { return string.Equals(s, n, StringComparison.OrdinalIgnoreCase); });
            st.Save();
            RefreshAll();
        }
    }

    // ------------------------------------------------------------------------
    // GameBoost.exe /uninstall  - used by "Apps & features", the Start menu
    // shortcut and the button inside the program.
    static class Uninstaller
    {
        public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\GameBoost";

        public static void Run(bool quiet)
        {
            if (!quiet)
            {
                DialogResult r = MessageBox.Show(
                    L.T("Удалить GameBoost с компьютера?\n\nВсе изменения программы (службы, схема питания, Xbox Game Bar) будут возвращены."),
                    L.T("Удаление GameBoost"), MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }

            // other running copies (in the tray) are stopped
            int self = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcessesByName("GameBoost"))
            {
                try { if (p.Id != self) { p.Kill(); p.WaitForExit(3000); } } catch { }
                finally { p.Dispose(); }
            }

            // everything the program changed goes back
            Settings st = Settings.Load();
            foreach (string name in st.StoppedServices) Sys.StartService(name);
            if (st.StateSaved)
            {
                if (!string.IsNullOrEmpty(st.SavedPowerPlan)) Sys.RunCapture("powercfg", "/setactive " + st.SavedPowerPlan);
                Sys.WriteDword(Sys.KeyDvr, "GameDVR_Enabled", st.SavedDvr);
                Sys.WriteDword(Sys.KeyCapture, "AppCaptureEnabled", st.SavedCapture);
                Sys.WriteDword(Sys.KeyGameBar, "AutoGameModeEnabled", st.SavedGameMode);
            }

            Sys.RunCapture("schtasks", "/delete /tn \"GameBoost\" /f");
            string[] linkDirs = new string[] {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
            };
            foreach (string d in linkDirs)
            {
                try { File.Delete(Path.Combine(d, "GameBoost.lnk")); } catch { }
                try { File.Delete(Path.Combine(d, "Удалить GameBoost.lnk")); } catch { }
                try { File.Delete(Path.Combine(d, "Uninstall GameBoost.lnk")); } catch { }
            }
            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false); } catch { }
            try { Directory.Delete(Settings.Dir, true); } catch { }

            if (!quiet) MessageBox.Show(L.T("GameBoost удалён."), L.T("Удаление GameBoost"), MessageBoxButtons.OK, MessageBoxIcon.Information);

            // The program folder (with this running exe) can only be removed after
            // this process has exited: a small script waits for it, removes the
            // folder (with retries), repeats the registry/task/settings clean-up
            // as a safety net and deletes itself.
            string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            bool removeDir = Path.GetFileName(dir).Equals("GameBoost", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(dir, "GameBoost.exe"));
            try
            {
                int pid = Process.GetCurrentProcess().Id;
                string script = Path.Combine(Path.GetTempPath(), "gameboost_uninstall_" + pid + ".cmd");
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("chcp 65001 >nul");
                sb.AppendLine(":wait");
                sb.AppendLine("tasklist /fi \"PID eq " + pid + "\" /nh /fo csv 2>nul | find \"\"\"" + pid + "\"\"\" >nul && (ping -n 2 127.0.0.1 >nul & goto wait)");
                if (removeDir)
                {
                    sb.AppendLine("for /l %%i in (1,1,20) do (");
                    sb.AppendLine("  rd /s /q \"" + dir + "\" >nul 2>&1");
                    sb.AppendLine("  if not exist \"" + dir + "\" goto removed");
                    sb.AppendLine("  ping -n 2 127.0.0.1 >nul");
                    sb.AppendLine(")");
                    sb.AppendLine(":removed");
                }
                sb.AppendLine("reg delete \"HKLM\\" + UninstallKey + "\" /f /reg:64 >nul 2>&1");
                sb.AppendLine("reg delete \"HKLM\\" + UninstallKey + "\" /f /reg:32 >nul 2>&1");
                sb.AppendLine("reg delete \"HKCU\\" + UninstallKey + "\" /f >nul 2>&1");
                sb.AppendLine("schtasks /delete /tn \"GameBoost\" /f >nul 2>&1");
                sb.AppendLine("rd /s /q \"" + Settings.Dir + "\" >nul 2>&1");
                sb.AppendLine("(goto) 2>nul & del /f /q \"%~f0\"");
                File.WriteAllText(script, sb.ToString(), new UTF8Encoding(false));

                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + script + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WorkingDirectory = Path.GetTempPath();
                Process.Start(psi);
            }
            catch { }
        }
    }

    static class Program
    {
        public static System.Threading.Mutex AppMutex;

        // language change: release the single-instance lock and start again
        public static void Restart()
        {
            try { if (AppMutex != null) { AppMutex.ReleaseMutex(); AppMutex.Close(); AppMutex = null; } } catch { }
            Application.Restart();
        }

        [STAThread]
        static void Main(string[] args)
        {
            L.Init(Settings.Load().Language);
            foreach (string a in args)
            {
                if (string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    Application.EnableVisualStyles();
                    bool quiet = false;
                    foreach (string b in args) { if (string.Equals(b, "/quiet", StringComparison.OrdinalIgnoreCase)) quiet = true; }
                    Uninstaller.Run(quiet);
                    return;
                }
            }
            bool created;
            using (System.Threading.Mutex m = new System.Threading.Mutex(true, "GameBoost_single_instance", out created))
            {
                AppMutex = m;
                if (!created)
                {
                    // right after a language restart the old copy may still be closing
                    bool got = false;
                    try { got = m.WaitOne(5000); } catch (System.Threading.AbandonedMutexException) { got = true; }
                    if (!got)
                    {
                        MessageBox.Show(L.T("GameBoost уже запущен (значок в трее)."), "GameBoost");
                        return;
                    }
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool hidden = false;
                foreach (string a in args) { if (string.Equals(a, "/tray", StringComparison.OrdinalIgnoreCase)) hidden = true; }
                Application.Run(new MainForm(hidden));
            }
        }
    }
}
