// The launcher: one window for everything a player sets before the title starts.
//
//  - asks once for the folder of the player's own copy of the title (a folder is enough: the
//    executable in it is found);
//  - settings: resolution and console profile, DLSS, frame generation, display mode, the card's
//    memory limit, texture loading, frame-rate target, priority, log, further switches;
//  - before the title starts, behind a loading screen: the title's shaders are translated (once
//    per build of the layer and set of switches) and the pipelines earlier runs asked for are
//    compiled, with the very switches of the run;
//  - starts the title, makes its window what "Display" says, and stays in the background:
//    F1 while playing opens the settings (each marked "at once" or "after restart"), with
//    "Restart the game" and "Quit the game";
//  - makes a desktop shortcut on the first start.
//
// It only starts victory.exe (beside it) with environment switches; nothing of the title is in
// it. Settings: %LOCALAPPDATA%\foxhound\launcher.ini. Logs: %LOCALAPPDATA%\foxhound\logs.
//
// Built by scripts\build-launcher.ps1 with the C# compiler of the .NET Framework that every
// Windows 10/11 has (C# 5: no newer syntax here).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Foxhound launcher")]
[assembly: AssemblyProduct("Foxhound")]
[assembly: AssemblyDescription("Settings and start for the foxhound layer")]
[assembly: AssemblyCompany("readmet3xt-lab")]
[assembly: AssemblyCopyright("GPL-3.0-or-later")]
[assembly: AssemblyVersion("0.8.2.0")]
[assembly: AssemblyFileVersion("0.8.2.0")]

namespace Foxhound
{
    // The launcher reads no keys, changes no other program's window and starts no system tools: the
    // game's own window tells it of F1 and F2 (VICTORY_LAUNCHER_KEYS) and takes its display mode itself
    // (VICTORY_DISPLAY). Those things, done from outside the game, made antivirus programs flag it.
    static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("dxgi.dll")] public static extern int CreateDXGIFactory1([In] ref Guid iid, out IDxgiFactory1 factory);
    }

    // DXGI's list of graphics adapters (only the calls the card choice makes; the others hold their
    // places in the interfaces' tables).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("29038f61-3839-4626-91fd-086879011a05")]
    interface IDxgiAdapter1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
    interface IDxgiFactory1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, out IDxgiAdapter1 adapter);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLinkObject { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int cmd);
        void SetShowCmd(int cmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    // launcher.ini: key=value lines; in a value a line break is written as \n, a backslash as two.
    class Store
    {
        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "foxhound");
        public static readonly string LogDir = Path.Combine(Dir, "logs");
        readonly Dictionary<string, string> values = new Dictionary<string, string>();
        static string File_ { get { return Path.Combine(Dir, "launcher.ini"); } }

        public static Store Load()
        {
            Store s = new Store();
            try
            {
                foreach (string line in File.ReadAllLines(File_, Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) s.values[line.Substring(0, eq)] = Unescape(line.Substring(eq + 1));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return s;
        }

        // \\ is a backslash, \n a line break (a path may hold "\n" itself).
        static string Unescape(string v)
        {
            StringBuilder b = new StringBuilder(v.Length);
            for (int i = 0; i < v.Length; i++)
            {
                if (v[i] == '\\' && i + 1 < v.Length) { i++; b.Append(v[i] == 'n' ? '\n' : v[i]); }
                else b.Append(v[i]);
            }
            return b.ToString();
        }

        public string Get(string key, string otherwise)
        {
            string v;
            return values.TryGetValue(key, out v) ? v : otherwise;
        }

        public bool Has(string key) { return values.ContainsKey(key); }

        public void Set(string key, string value) { values[key] = value ?? ""; }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                List<string> lines = new List<string>();
                foreach (KeyValuePair<string, string> p in values) lines.Add(p.Key + "=" + p.Value.Replace("\r", "").Replace("\\", "\\\\").Replace("\n", "\\n"));
                lines.Sort(StringComparer.Ordinal);
                File.WriteAllLines(File_, lines.ToArray(), new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Whether Windows can give programs the memory the game needs: RAM and page file together (the
    // commit limit). While the game runs the test PC commits about 48 GB in all (31 GB of RAM, the rest
    // in its page file); past the limit allocations fail and the title stops ("Failed to allocate ...").
    // A page file whose size Windows manages grows as needed: no warning then.
    // Windows 10's own Direct3D 12 refuses the root signatures every translated shader uses (descriptor
    // heaps indexed directly); victory.exe then loads Microsoft's newer runtime (the D3D12 Agility SDK)
    // from a D3D12 folder beside it (apps\victory\src\agility.rs). `victory get-d3d12` fetches it.
    static class D3d12Check
    {
        static bool Windows10()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    int build;
                    return k != null && int.TryParse(Convert.ToString(k.GetValue("CurrentBuildNumber", "")), out build) && build < 22000;
                }
            }
            catch (Exception) { return false; }
        }

        // True on Windows 10 while D3D12\D3D12Core.dll is not beside victory.exe.
        public static bool Missing(string here)
        {
            return Windows10() && !File.Exists(Path.Combine(Path.Combine(here, "D3D12"), "D3D12Core.dll"));
        }

        public const string Question =
            "This is Windows 10. Its own Direct3D 12 refuses the root signatures the game's translated shaders need, and the game would stop at the start.\n\n" +
            "Microsoft's newer runtime (the D3D12 Agility SDK, D3D12Core.dll) takes them. Download it now from nuget.org (about 20 MB, once)?\n\n" +
            "It goes into the D3D12 folder beside victory.exe and is kept only when Microsoft signed it. It is Microsoft's, under Microsoft's licence (saved beside it).";
    }

    static class MemoryCheck
    {
        [StructLayout(LayoutKind.Sequential)]
        class Status
        {
            public uint Length = 64;
            public uint Load;
            public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtended;
        }

        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] Status s);

        // RAM and page file at least, in GB.
        const double Needed = 52;

        // The PC's RAM in GB (0: not known).
        public static double RamGb()
        {
            Status s = new Status();
            return GlobalMemoryStatusEx(s) ? s.TotalPhys / 1073741824.0 : 0;
        }

        // Null when there is enough, else the warning's text.
        public static string Warning()
        {
            Status s = new Status();
            if (!GlobalMemoryStatusEx(s)) return null;
            double ram = s.TotalPhys / 1073741824.0;
            double most = MostPageFileGb();
            if (most < 0) return ManagedWarning(s, ram);
            if (ram + most >= Needed) return null;
            string file = most == 0 ? "no page file" : string.Format("a page file of at most {0:0} GB", most);
            return string.Format(
                "Windows can give programs at most {0:0} GB of memory on this PC: {1:0} GB of RAM and {2}.\n\n" +
                "While the game runs, the test PC uses about 48 GB of it. When Windows runs out, the game stops, often with \"Failed to allocate\".\n\n" +
                "Fix: Start, type \"View advanced system settings\", then Performance: Settings, Advanced, Virtual memory: Change. Tick \"Automatically manage paging file size for all drives\" (or set a maximum of at least {3:0} MB), then restart Windows.\n\n" +
                "Play anyway?",
                ram + most, ram, file, Math.Ceiling(Needed - ram) * 1024);
        }

        // For a page file whose size Windows manages: null when it can grow far enough, else the
        // warning's text. Windows grows such a file only as far as the drive's free space and its own
        // cap (three times the RAM or 4 GB, at most an eighth of the drive) let it. Issue #9: a PC with
        // 32 GB of RAM stood at a limit of 35 GB, 3.3 GB of it left, when the title stopped with
        // "Failed to allocate upload buffer" as its world loaded.
        static string ManagedWarning(Status s, double ram)
        {
            // (The commit limit less the RAM: the page files' present size.)
            return ManagedWarning(PagingFiles(), ram, Math.Max(0, (s.TotalPageFile - s.TotalPhys) / 1073741824.0), DriveGb);
        }

        // A drive's free space and size in GB, null when they cannot be read.
        static double[] DriveGb(string drive)
        {
            try
            {
                DriveInfo info = new DriveInfo(drive);
                return new double[] { info.AvailableFreeSpace / 1073741824.0, info.TotalSize / 1073741824.0 };
            }
            catch (Exception) { return null; }
        }

        // ManagedWarning for the page file entries `files`, `ram` and `now` GB of RAM and page files,
        // and drives as `readDrive` reads them (free space, size).
        static string ManagedWarning(string[] files, double ram, double now, Func<string, double[]> readDrive)
        {
            if (files == null) return null;
            List<string> drives = new List<string>();
            foreach (string f in files)
            {
                string[] p = f.Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 0) continue;
                long min = 0, max = 0;
                bool managed = p[0].StartsWith("?") || p.Length < 3
                    || (long.TryParse(p[1], out min) && long.TryParse(p[2], out max) && min == 0 && max == 0);
                if (!managed) return null;                                  // fixed and managed together: not judged
                if (!p[0].StartsWith("?") && (p[0].Length < 2 || p[0][1] != ':')) return null;
                string drive = p[0].StartsWith("?") ? (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") : p[0].Substring(0, 2);
                if (!drives.Contains(drive.ToUpperInvariant())) drives.Add(drive.ToUpperInvariant());
            }
            if (drives.Count == 0) return null;
            double free = 0, cap = 0;
            foreach (string d in drives)
            {
                double[] gb = readDrive(d);
                if (gb == null) return null;
                free += gb[0];
                cap += Math.Min(Math.Max(3 * ram, 4), gb[1] / 8);
            }
            double reach = ram + Math.Min(now + free, cap);
            if (reach >= Needed) return null;
            string where = string.Join(", ", drives.ToArray());
            // (Space freed helps only while Windows' own cap is far enough off.)
            bool byDisk = now + free < cap && ram + cap >= Needed;
            return string.Format(
                "Windows manages the page file's size, but it can grow only so far: Windows can give programs at most about {0:0} GB of memory on this PC ({1:0} GB of RAM, a page file of {2:0} GB now on {3}, {4}).\n\n" +
                "While the game runs, the test PC uses about 48 GB of it. When Windows runs out, the game stops, often with \"Failed to allocate\".\n\n" +
                "Fix: {5}, then restart Windows.\n\n" +
                "Play anyway?",
                reach, ram, now, where,
                byDisk ? string.Format("{0:0} GB free there", free) : string.Format("Windows grows it to at most {0:0} GB there", cap),
                byDisk
                    ? string.Format("free at least {0:0} GB on {1}, or put the page file on a drive with more free space (Start, type \"View advanced system settings\", then Performance: Settings, Advanced, Virtual memory: Change)", Math.Ceiling(Needed - reach), where)
                    : string.Format("set a page file of a fixed size instead (Start, type \"View advanced system settings\", then Performance: Settings, Advanced, Virtual memory: Change; untick \"Automatically manage\", choose \"Custom size\" with a maximum of at least {0:0} MB)", Math.Ceiling(Needed - ram) * 1024));
        }

        // The registry's page file entries ("path min max" in MB), null when they cannot be read.
        static string[] PagingFiles()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management"))
                {
                    return k == null ? null : k.GetValue("PagingFiles") as string[];
                }
            }
            catch (Exception) { return null; }
        }

        // The most the page files may grow to, in GB: -1 when Windows manages a size (it grows as
        // needed, ManagedWarning) or the setting cannot be read.
        static double MostPageFileGb()
        {
            string[] files = PagingFiles();
            if (files == null) return -1;
            double sum = 0;
            foreach (string f in files)
            {
                string[] p = f.Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 0) continue;
                if (p[0].StartsWith("?") || p.Length < 3) return -1;    // managed by Windows
                long min, max;
                if (!long.TryParse(p[1], out min) || !long.TryParse(p[2], out max)) return -1;
                if (min == 0 && max == 0) return -1;                    // "System managed size"
                sum += max / 1024.0;
            }
            return sum;                                                 // 0: no page file
        }
    }

    // The graphics card a run uses, by the layer's rule: the first hardware adapter whose name holds
    // VICTORY_ADAPTER (a further switch or the environment), else the one with the most memory of its own.
    // The choice is DXGI's: the registry's figure for an integrated GPU can be larger than a graphics
    // card's (issue #14). The size is the registry's for the chosen card where it has one.
    class Card
    {
        public string Name = "";
        public double Gb;   // 0: not found
        public bool Nvidia { get { return Name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0; } }
        // DLSS Multi Frame Generation (3x, 4x): GeForce RTX 50 cards.
        public bool Rtx50 { get { return Nvidia && System.Text.RegularExpressions.Regex.IsMatch(Name, @"RTX\s*50\d\d"); } }
        public bool Amd { get { return Name.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 || Name.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0; } }

        public static Card Detect()
        {
            string named = Environment.GetEnvironmentVariable("VICTORY_ADAPTER") ?? "";
            foreach (string raw in Store.Load().Get("extra", "").Split('\n'))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0 || line.StartsWith("#")) continue;
                string key = line.Substring(0, eq).Trim().ToUpperInvariant();
                if (key == "VICTORY_ADAPTER" || key == "ADAPTER") named = line.Substring(eq + 1).Trim();
            }
            named = named.Trim();
            Card best = new Card();
            try
            {
                Guid iid = typeof(IDxgiFactory1).GUID;
                IDxgiFactory1 factory;
                if (Native.CreateDXGIFactory1(ref iid, out factory) == 0 && factory != null)
                {
                    long most = -1;
                    for (uint i = 0; i < 64; i++)
                    {
                        IDxgiAdapter1 a;
                        if (factory.EnumAdapters1(i, out a) != 0 || a == null) break;
                        DxgiAdapterDesc1 d;
                        int hr = a.GetDesc1(out d);
                        Marshal.ReleaseComObject(a);
                        if (hr != 0 || (d.Flags & 2) != 0) continue;   // 2: the software adapter
                        long own = (long)d.DedicatedVideoMemory.ToUInt64();
                        string name = (d.Description ?? "").Trim();
                        if (named.Length > 0 && name.IndexOf(named, StringComparison.OrdinalIgnoreCase) >= 0) { best.Name = name; best.Gb = own / 1073741824.0; break; }
                        if (own > most) { most = own; best.Name = name; best.Gb = own / 1073741824.0; }
                    }
                    Marshal.ReleaseComObject(factory);
                }
            }
            catch (Exception) { }
            if (best.Name.Length == 0) return FromRegistry(null);
            Card listed = FromRegistry(best.Name);
            if (listed.Gb > 0) best.Gb = listed.Gb;
            return best;
        }

        // The registry's cards: the one named (null: the one with the most memory).
        static Card FromRegistry(string only)
        {
            Card best = new Card();
            try
            {
                using (RegistryKey cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    if (cls == null) return best;
                    foreach (string sub in cls.GetSubKeyNames())
                    {
                        try
                        {
                            using (RegistryKey k = cls.OpenSubKey(sub))
                            {
                                if (k == null) continue;
                                object size = k.GetValue("HardwareInformation.qwMemorySize");
                                object name = k.GetValue("DriverDesc");
                                if (size == null || name == null) continue;
                                if (only != null && !string.Equals(name.ToString().Trim(), only, StringComparison.OrdinalIgnoreCase)) continue;
                                double gb = Convert.ToInt64(size) / 1073741824.0;
                                if (gb > best.Gb) { best.Gb = gb; best.Name = name.ToString(); }
                            }
                        }
                        catch (Exception) { }   // subkeys this user may not open
                    }
                }
            }
            catch (Exception) { }
            return best;
        }
    }

    class Opt
    {
        public string Key, Label, Otherwise, Hint;
        public string[] Values, Names;
        public bool Live;   // takes effect at once, in a running game
        public Opt(string key, string label, bool live, string otherwise, string[] values, string[] names, string hint)
        {
            Key = key; Label = label; Live = live; Otherwise = otherwise; Values = values; Names = names; Hint = hint;
        }
    }

    static class Settings
    {
        public static Opt[] Options(Card card)
        {
            string cardText = card.Gb > 0 ? string.Format("{0}, {1:0.#} GB", card.Name, card.Gb) : "not found";
            return new Opt[] {
                new Opt("resolution", "Resolution", false, "1440",
                    new string[] { "1080", "1440", "4k" },
                    new string[] { "1080p class: Series S profile (lightest)", "1440p: Series X profile (tested)", "4K: Series X profile" },
                    "The console profile the title is told it runs on, and its output size. Series S: the title's own low-resolution scene (1080p output), the lightest on the card's memory; for cards under 12 GB, with DLSS and Frame Generation as on Series X. 1440p on the Series X profile is the tested choice. 4K is the profile's stock output (scene 1440p unless DLSS sets it)."),
                new Opt("dlss", "DLSS", false, "balanced",
                    new string[] { "off", "dlaa", "quality", "balanced", "performance" },
                    new string[] { "Off (the title's own upscaling)", "DLAA (scene at full size)", "Quality (scene at 67%)", "Balanced (scene at 58%)", "Performance (scene at 50%)" },
                    "NVIDIA RTX cards, both profiles (on Series S it takes the place of the title's own upscaling to 1080p). Needs the folder of NVIDIA's Streamline SDK (set above; NVIDIA's licence does not let it be shipped here). A smaller scene is less work for the card; where the processor is the limit it changes nothing."),
                new Opt("framegen", "Frame Generation", false, "0",
                    card.Rtx50 ? new string[] { "0", "1", "3", "4", "fsr", "lossless" } : new string[] { "0", "1", "fsr", "lossless" },
                    card.Rtx50
                        ? new string[] { "Off", "2x (needs DLSS)", "3x (Multi Frame Generation, untested)", "4x (Multi Frame Generation, untested)", "AMD FSR 3, 2x", "Lossless Scaling (start it yourself)" }
                        : new string[] { "Off", "On (RTX 40 or later, needs DLSS)", "AMD FSR 3, 2x", "Lossless Scaling (start it yourself)" },
                    "DLSS Frame Generation: frames between the title's are made by the card (smoother, not more responsive; best from 30 fps up). Needs DLSS on, hardware-accelerated GPU scheduling in Windows, and full screen (in a window it shows no extra frames). 3x and 4x (RTX 50 only) are DLSS Multi Frame Generation, not tested here. " +
                    "AMD FSR 3: frames between the title's made in the game from its depth and motion vectors, with the picture without the interface (any card; on the Series X profile it needs DLSS upscaling, and choosing it sets DLSS to Balanced). Needs AMD's FidelityFX files (amd_fidelityfx_loader_dx12.dll and amd_fidelityfx_framegeneration_dx12.dll from AMD's FidelityFX SDK, MIT licence) in a fidelityfx folder beside victory.exe. On the development PC: about 27 rendered and 54 shown a second, smoother, but with artefacts where frames differ most at this base rate (rain, hard edges such as binocular and letterbox borders, thin details); with DLSS Quality the whole PC froze after a few minutes of busy play, with Balanced not in 14 minutes. " +
                    "Lossless Scaling: the game is set up for the Lossless Scaling app's frame generation, which you start yourself (LSFG, X2 or Adaptive, then Scale and click the game): borderless full screen, DLSS Frame Generation off, frames shown at the next refresh. It sees the finished picture, so the interface and small bright details can smear, and it shares the card with the game: on the development PC busy scenes fell to 15 rendered and 30 shown a second. This choice sets the game up as in the one session that did not freeze there (a window, DLSS Balanced, 2.5 GB of the card left to the app, our helper threads at normal priority); with DLSS Quality and full screen two sessions froze the whole PC. " +
                    "Experimental: reports of the title stopping at its first loading with DLSS on: with the 60 fps frame rate (RTX 4090, RTX 5070 Ti), and with 30 fps on a PC whose memory for programs (RAM and page file) was nearly used up (RTX 5070, issue #9)."),
                new Opt("display", "Display", false, "fullscreen",
                    new string[] { "fullscreen", "borderless", "windowed" },
                    new string[] { "Fullscreen (borderless, fills the monitor)", "Borderless window", "Window with a title bar (shows fps)" },
                    "How the game's window is shown (the game sets it when it starts). Exclusive fullscreen is not available."),
                new Opt("vram", "VRAM limit", false, "auto",
                    new string[] { "auto", "6", "8", "10", "12", "16", "20", "24" },
                    new string[] { "Auto (what Windows gives; card: " + cardText + ")", "6 GB", "8 GB", "10 GB", "12 GB", "16 GB", "20 GB", "24 GB" },
                    "The most of the card's memory the layer plans with. Auto: the budget Windows reports. A lower limit leaves memory to other programs and keeps a small card from overflowing into the PC's memory (which is slow). The tested setup uses 11.6 GB at 1440p; under 12 GB choose the Series S profile."),
                new Opt("textures", "Texture loading", false, "auto",
                    new string[] { "auto", "sharp", "ondemand" },
                    new string[] { "Auto (all detail)", "All detail loaded (sharp)", "Detail on demand (less VRAM, blurry or missing textures)" },
                    "All detail loaded: every texture level is put on the card. On demand: levels are loaded as they are needed; less memory, but on a full card textures stay blurry or missing (Series S test at 6 GB, 2026-11-28). Auto: all detail on every card."),
                new Opt("water", "Water", false, "light",
                    new string[] { "light", "nopatches" },
                    new string[] { "With its light (dark patches can show)", "No dark patches (darker water, faster)" },
                    "The water's see-through light is made tile by tile by two of the game's programs whose translation for NVIDIA cards leaves some tiles black: dark patches around boats, people and floating objects. Leaving them out removes every patch and about 15 ms of the card's work a frame in water scenes, and the water looks darker and bluer (no teal glow). A real fix of the translation would bring the light back without the patches."),
                new Opt("ambient", "Dark areas", false, "0.8",
                    new string[] { "0.6", "0.8", "1.0", "1.3", "1.6" },
                    new string[] { "Darker (0.6)", "As tested (0.8)", "Brighter (1.0)", "Bright (1.3)", "Brightest (1.6)" },
                    "Ray tracing is off: an estimate stands in for the light that reaches rooms and shadows indirectly. This is the share of that estimate that is used; a higher value lifts dark rooms and shadows."),
                new Opt("fps", "Frame rate", false, "title",
                    new string[] { "title", "40", "60" },
                    new string[] { "30 fps (the title's own)", "40 fps (experimental)", "60 fps (up to 60; uneven in busy scenes)" },
                    "The rate the title is told to run at (its own setting is 30; its frame time, its limiter and its simulation step follow, so the game is not faster, only smoother). The layer needs about 26 ms a frame in gameplay on the tested PC, so 40 is near what it reaches and 60 is not reached yet; frames then come as fast as they are made. Frame Generation doubles what is shown. Experimental: with 60 fps and DLSS two runs stopped where the world first loads (\"Failed to allocate upload buffer\", issue #9); at 30 fps one PC did too, with its memory for programs (RAM and page file) nearly used up."),
                new Opt("profile", "Profile", false, "1",
                    new string[] { "1", "2", "3", "4" },
                    new string[] { "Profile 1 (the saves so far)", "Profile 2", "Profile 3", "Profile 4" },
                    "Separate players on one PC: each profile has its own saves and game settings (a data folder of its own under %LOCALAPPDATA%\victory), and its own name in the game (Player, Player 2, ...). Profile 1 is the folder every earlier version used."),
                new Opt("priority", "Process priority", true, "normal",
                    new string[] { "normal", "above", "high" },
                    new string[] { "Normal", "Above normal", "High" },
                    "The priority Windows gives the game's process. Changes at once. Higher can steady frame times when other programs are busy."),
                new Opt("build", "Layer build", false, "release",
                    new string[] { "release", "diag" },
                    new string[] { "Release", "Diagnostics (slower; F2 saves the frame)" },
                    "Diagnostics: for finding faults. Needs victory-diag.exe beside the launcher (built from the source with the diagnostics feature; not in the release). While playing, F2 saves the frame being drawn, with everything needed to look at it later, under %LOCALAPPDATA%\\foxhound\\captures (several GB each)."),
                new Opt("log", "Log", false, "full",
                    new string[] { "full", "warn" },
                    new string[] { "Full (for bug reports)", "Warnings only" },
                    "What a run writes to its log file (about 50 MB an hour when full; the last 8 logs are kept)."),
            };
        }

        // The switch set tested on an RTX 4070 SUPER (see scripts\play-foxhound.ps1 for what each is).
        static readonly string[] Base = {
            "VICTORY_THIN=1", "VICTORY_JOIN_PARTS=8", "VICTORY_RELAY=2", "VICTORY_RELAY_COPY=1", "VICTORY_WIDE_BACK=1",
            "VICTORY_CARD_REHASH_RUNS=1", "VICTORY_JOIN_COPIES=1", "VICTORY_CARD_STEPS=2", "VICTORY_CARD_AWAKE=1",
            "VICTORY_CARD_BUFFERS_MIN_KB=64", "VICTORY_INDIRECT_WINDOW=1", "VICTORY_INDIRECT_BATCH=2", "VICTORY_UPLOAD_AHEAD=1",
            "VICTORY_SHOW_AFTER=1", "VICTORY_MAP_THREADS=1", "VICTORY_WC_NO_BACK=1", "VICTORY_WC_NO_BACK_MIN_KB=1024",
            "VICTORY_SOFT_VIEWS=copies", "VICTORY_TEXTURE_POOL=1", "VICTORY_RIPE_BLOCKS=0", "VICTORY_TEXTURE_NO_WAIT=1",
            "VICTORY_TEXTURE_CATCHUP=0", "VICTORY_TEXTURE_STAGE_MS=16", "VICTORY_LEVELS_ON_DEMAND=0", "VICTORY_PRELUDE_UPLOADS=1",
            "VICTORY_SHOW_NEW_LATER=1", "VICTORY_POOL_SMALL=0", "VICTORY_TABLED_REREAD=1", "VICTORY_QUEUE_HOST_TEXTURES=0",
            // A frame's texture passes within 8 ms together; helpers woken at each submission's start (PR #13).
            "VICTORY_TEXSPK_PASS_MS=8", "VICTORY_PASSES_HOT=1",
            // Submissions prepared while the one before is sent, the write watch asked beside the first steps,
            // card steps' slots on the sender (v0.8.2; measured with DLSS Balanced and 60 fps on an RTX 4070 SUPER).
            "VICTORY_SUBMIT_SPLIT=1", "VICTORY_ASK_FIRST=1", "VICTORY_OFF_LINE=1",
            // Write faults open guarded blocks without the guards' lock (issue #8): the title's threads
            // waited 13-17 ms a frame for it; frame time 2-3 % lower (runs mem5/mem6).
            "VICTORY_FAULT_UNLOCKED=1",
            // Stores of the title's into guarded memory done beside the guard, and blocks written again and again
            // left open for 50 ms (session opt1, 2026-11-28, 34 A/B phases: waits for the guards 8.7 -> 2.5 ms a
            // frame, changes of protection 14.3 -> 8.7 ms; on in every short launch after it, no fault seen).
            "VICTORY_STORE_BESIDE=1", "VICTORY_GUARD_HOT=50",
            "VICTORY_HEAP_SYNC_FIRST=1", "VICTORY_SYNC_IN_PLACE=1", "VICTORY_SPANS_QUICK=1", "VICTORY_SYNC_FINE=1",
            "VICTORY_HEAP_SYNC_AT_SUBMIT=1", "VICTORY_HELPER_PRIORITY=1", "VICTORY_AMBIENT=0.8", "VICTORY_AMBIENT_AIR=1.5",
            "VICTORY_AMBIENT_SPECULAR=1", "VICTORY_EARLY_DEPTH=1", "VICTORY_LEAVE_OUT=02384a60fda6f2d0,731a39171b568298",
            "VICTORY_PIPELINE_BOOK=1",
        };

        // Switches that do not change a shader's translation: left out of the stamp that decides
        // whether the shaders are gone through again.
        public static readonly string[] NotOfShaders = {
            "VICTORY_DLSS", "VICTORY_DLSS_MODE", "VICTORY_FRAMEGEN", "VICTORY_STREAMLINE_DIR", "VICTORY_VRAM_BUDGET_MB",
            "VICTORY_FRAME_INTERVAL_MS", "VICTORY_RECORD", "VICTORY_LOG", "VICTORY_GAME_DIR", "VICTORY_LEVELS_ON_DEMAND", "VICTORY_RIPE_BLOCKS",
            "VICTORY_AMBIENT", "VICTORY_AMBIENT_AIR", "VICTORY_AMBIENT_SPECULAR", "VICTORY_DISPLAY", "VICTORY_LAUNCHER_KEYS", "VICTORY_CONTROLS_FILE",
            "VICTORY_PLACED_ORDER", "VICTORY_FRAMEGEN_FRAMES", "VICTORY_DATA_DIR", "VICTORY_GAMERTAG", "VICTORY_TEARING", "VICTORY_FSR_FRAMEGEN", "VICTORY_LEAVE_OUT", "VICTORY_HELPER_PRIORITY", "VICTORY_FG_RECT", "VICTORY_FG_BARS_CLEAR",
        };

        public static bool SeriesS(Store s) { return s.Get("resolution", "1440") == "1080"; }

        public static readonly string CaptureDir = Path.Combine(Store.Dir, "captures");

        public static bool DiagThere() { return File.Exists(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "victory-diag.exe")); }

        public static bool Diag(Store s) { return s.Get("build", "release") == "diag" && DiagThere(); }

        public static string StreamlineDir(Store s)
        {
            string dir = s.Get("streamline_dir", "");
            return dir.Length > 0 && File.Exists(Path.Combine(dir, "sl.interposer.dll")) ? dir : "";
        }

        // Where the layer keeps its caches unless told otherwise (victory-core's default).
        public static readonly string DefaultCacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "victory", "cache");

        // The cache folder chosen in the launcher, if it is still there ("": the default).
        public static string CacheDir(Store s)
        {
            string dir = s.Get("cache_dir", "");
            return dir.Length > 0 && Directory.Exists(dir) ? dir : "";
        }

        public static bool DlssUsable(Store s, Card card)
        {
            return StreamlineDir(s).Length > 0 && (card.Nvidia || card.Gb == 0);
        }

        public static Dictionary<string, string> Environment_(Store s, Card card)
        {
            Dictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string kv in Base) { int eq = kv.IndexOf('='); env[kv.Substring(0, eq)] = kv.Substring(eq + 1); }
            string res = s.Get("resolution", "1440");
            if (res == "1440") env["VICTORY_NATIVE_1440P"] = "1";
            string dlss = s.Get("dlss", "balanced");
            if (dlss != "off" && DlssUsable(s, card))
            {
                env["VICTORY_DLSS"] = "1";
                env["VICTORY_DLSS_MODE"] = dlss;
                env["VICTORY_STREAMLINE_DIR"] = StreamlineDir(s);
                string fg = s.Get("framegen", "0");
                if (fg == "1" || fg == "3" || fg == "4")
                {
                    env["VICTORY_FRAMEGEN"] = "1";
                    // 3x and 4x: Multi Frame Generation, RTX 50 only (the layer asks no more than the card can).
                    if (fg != "1" && card.Rtx50) env["VICTORY_FRAMEGEN_FRAMES"] = fg;
                }
            }
            double limit;
            if (double.TryParse(s.Get("vram", "auto"), out limit)) env["VICTORY_VRAM_BUDGET_MB"] = ((int)(limit * 1024)).ToString();
            string textures = s.Get("textures", "auto");
            // (auto was "on demand under 11 GB" until 2026-11-28: on a 6 GB card it left the opening's textures and
            // models missing, ~19,600 waiting; off, as the layer's default, they load)
            if (textures == "ondemand") env["VICTORY_LEVELS_ON_DEMAND"] = "1";
            env["VICTORY_AMBIENT"] = s.Get("ambient", "0.8");
            env["VICTORY_DISPLAY"] = s.Get("display", "fullscreen");
            // Water without its tiled light (the two programs that leave black tiles on NVIDIA).
            if (s.Get("water", "light") == "nopatches") env["VICTORY_LEAVE_OUT"] = env["VICTORY_LEAVE_OUT"] + ",5dc3b25986622949,6f225b641c5b0708";
            // Lossless Scaling (an app the player starts): DLSS Frame Generation off (the DLSS block above sets it only
            // for 1, 3 and 4), borderless full screen, and frames shown at the next refresh, so its capture of the
            // window gets whole frames.
            // AMD FSR 3 frame generation (the layer checks AMD's signatures; without the files it stays off and says so).
            if (s.Get("framegen", "0") == "fsr")
            {
                env["VICTORY_FSR_FRAMEGEN"] = "1";
                // Generation kept inside the picture, the letterbox and binocular bars cleared (VIctory-NVIDIA 12e9a1c9).
                env["VICTORY_FG_RECT"] = "auto";
                env["VICTORY_FG_BARS_CLEAR"] = "1";
            }
            if (s.Get("framegen", "0") == "lossless")
            {
                // As in the one Lossless Scaling session that did not freeze the development PC (2026-11-30): a window
                // (the app scales it), our helper threads at normal priority, frames at the next refresh, and 2.5 GB of
                // the card left to the app when the card's memory is set to automatic.
                env["VICTORY_DISPLAY"] = "windowed";
                env["VICTORY_TEARING"] = "0";
                env["VICTORY_HELPER_PRIORITY"] = "0";
                if (!env.ContainsKey("VICTORY_VRAM_BUDGET_MB") && card.Gb > 4) env["VICTORY_VRAM_BUDGET_MB"] = ((int)((card.Gb - 2.5) * 1024)).ToString();
            }
            env["VICTORY_LAUNCHER_KEYS"] = "1";
            if (!File.Exists(ControlSet.FilePath)) new ControlSet().Save();
            env["VICTORY_CONTROLS_FILE"] = ControlSet.FilePath;
            if (CacheDir(s).Length > 0) env["VICTORY_CACHE_DIR"] = CacheDir(s);
            string fps = s.Get("fps", "title");
            if (fps == "40") env["VICTORY_FRAME_INTERVAL_MS"] = "25";
            else if (fps == "60") env["VICTORY_FRAME_INTERVAL_MS"] = "16.667";
            // Profiles 2-4: saves and settings in a data folder of their own (issue #11).
            string profile = s.Get("profile", "1");
            if (profile == "2" || profile == "3" || profile == "4")
            {
                env["VICTORY_DATA_DIR"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "victory", "data-profile" + profile);
                env["VICTORY_GAMERTAG"] = "Player " + profile;
            }
            if (s.Get("log", "full") == "warn") env["VICTORY_LOG"] = "warn";
            if (Diag(s)) env["VICTORY_RECORD"] = CaptureDir;
            foreach (string raw in s.Get("extra", "").Split('\n'))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0 || line.StartsWith("#")) continue;
                string name = line.Substring(0, eq).Trim();
                if (!name.StartsWith("VICTORY_", StringComparison.OrdinalIgnoreCase)) name = "VICTORY_" + name;
                env[name.ToUpperInvariant()] = line.Substring(eq + 1).Trim();
            }
            return env;
        }

        // The title's executable in a folder (or one folder below it); null: none or several.
        public static string FindExecutable(string folder)
        {
            try
            {
                string found = OneExecutable(folder);
                if (found != null) return found;
                foreach (string sub in Directory.GetDirectories(folder))
                {
                    found = OneExecutable(sub);
                    if (found != null) return found;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        static string OneExecutable(string folder)
        {
            string[] exes;
            try { exes = Directory.GetFiles(folder, "*.exe"); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            if (exes.Length == 1) return exes[0];
            string game = null;
            int games = 0;
            foreach (string e in exes)
                if (Path.GetFileName(e).StartsWith("game", StringComparison.OrdinalIgnoreCase)) { game = e; games++; }
            return games == 1 ? game : null;
        }
    }

    // The "Recommended settings" button: looks at the graphics card (model, memory), the monitor (pixels, refresh
    // rate), the RAM, the processor's threads and Windows' GPU scheduling, and picks the lists' values for the
    // highest frame rate that keeps the picture. Measured on one PC only (RTX 4070 SUPER 12 GB, 1440p, 32 GB,
    // 16 threads): what is chosen for other hardware follows the rules below, not tests, and the window says so.
    static class Recommended
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DevMode
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public short SpecVersion, DriverVersion, Size, DriverExtra;
            public int Fields, PositionX, PositionY, DisplayOrientation, DisplayFixedOutput;
            public short Color, Duplex, YResolution, TTOption, Collate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
            public short LogPixels;
            public int BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
            public int ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsW(string device, int mode, ref DevMode dm);

        // The primary monitor's mode in real pixels (whatever Windows' scaling is) and its refresh rate; zeros: not known.
        public static void Monitor(out int width, out int height, out int hz)
        {
            width = height = hz = 0;
            try
            {
                DevMode dm = new DevMode();
                dm.Size = (short)Marshal.SizeOf(typeof(DevMode));
                if (EnumDisplaySettingsW(null, -1, ref dm)) { width = dm.PelsWidth; height = dm.PelsHeight; hz = dm.DisplayFrequency; }
            }
            catch (Exception) { }
        }

        // 20, 30, 40, 50 for a GeForce RTX card of that series; 0: another card.
        static int RtxSeries(Card card)
        {
            if (!card.Nvidia) return 0;
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(card.Name, @"RTX\s*(\d\d)\d\d");
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }

        // Windows' hardware-accelerated GPU scheduling, which DLSS Frame Generation needs: 1 on, 0 off, -1 not known.
        public static int GpuScheduling()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers"))
                {
                    object v = k == null ? null : k.GetValue("HwSchMode");
                    if (v == null) return -1;
                    return Convert.ToInt32(v) == 2 ? 1 : 0;
                }
            }
            catch (Exception) { return -1; }
        }

        // What was found, the values to set (list key, value) in the lists' order, and what the user should know.
        public static List<KeyValuePair<string, string>> For(Store store, Card card, out string found, List<string> notes)
        {
            int width, height, hz;
            Monitor(out width, out height, out hz);
            double ram = MemoryCheck.RamGb();
            int threads = Environment.ProcessorCount;
            found = string.Format("Graphics card: {0}\nMonitor: {1}\nRAM: {2}\nProcessor: {3} threads",
                card.Gb > 0 ? string.Format("{0}, {1:0.#} GB", card.Name, card.Gb) : "not found",
                width > 0 ? string.Format("{0} x {1}{2}", width, height, hz > 1 ? ", " + hz + " Hz" : "") : "not found",
                // (Windows reports a little less than is installed: 31.2 of 32 GB.)
                ram > 0 ? string.Format("{0:0} GB", Math.Ceiling(ram)) : "not found",
                threads);
            List<KeyValuePair<string, string>> picks = new List<KeyValuePair<string, string>>();
            // The console profile and the output: by the card's memory, then by the monitor (v0.8.2 tiers; measured on a
            // 12 GB card only, the others follow from memory use: the Series X profile takes about 11.6 GB at 1440p).
            string res = store.Get("resolution", "1440");
            if (card.Gb <= 0) notes.Add("No graphics card was found: the resolution is left as it is.");
            else if (card.Gb < 10)
            {
                res = "1080";
                notes.Add(string.Format("{0:0} GB of card memory: the Series S profile (1080p inside), the lightest on memory. Close other programs that use the graphics card.", card.Gb));
            }
            else if (card.Gb >= 15.5 && height >= 2160)
            {
                res = "4k";
                notes.Add("4K monitor and 16 GB or more of card memory: 4K output. Not tested on the development PC, which has a 1440p monitor.");
            }
            else
            {
                res = "1440";
                if (height > 0 && height < 1440) notes.Add(string.Format("The monitor is {0} x {1}: the 1440p picture is scaled to it.", width, height));
                else if (height >= 2160) notes.Add("4K monitor, but under 16 GB of card memory: 1440p, scaled to the monitor.");
            }
            picks.Add(new KeyValuePair<string, string>("resolution", res));
            // DLSS: the scene's size. The processor is the limit on the tested PC, so the sharper modes cost little.
            bool usable = Settings.DlssUsable(store, card);
            int series = RtxSeries(card);
            bool generate = false;
            if (usable)
            {
                // Under 10 GB: Performance (memory); 10 to 19 GB: Balanced (4K: Performance); 20 GB and more: Quality (4K: Balanced).
                string mode = card.Gb > 0 && card.Gb < 10 ? "performance"
                    : card.Gb >= 19.5 ? (res == "4k" ? "balanced" : "quality")
                    : res == "4k" ? "performance" : "balanced";
                picks.Add(new KeyValuePair<string, string>("dlss", mode));
                // Frame Generation: left off. On the tested PC (2026-11-29) it held the title at 14 fps (the present
                // call blocked about 67 ms a frame), cost 1.4 GB of card memory and smeared the interface when
                // the picture without it was missing.
                if (series >= 40)
                    notes.Add("Frame Generation is left off: on the tested PC it dropped the game to 14 fps and smeared the interface. It can still be turned on by hand.");
                picks.Add(new KeyValuePair<string, string>("framegen", generate ? "1" : "0"));
            }
            else if (card.Nvidia && series >= 20 && Settings.StreamlineDir(store).Length == 0)
                notes.Add("DLSS is not set up: choose the Streamline folder above, then press this button again.");
            // 60: the title's limit lifted. On the tested PC (2026-11-30, 300 s from the bench save) gameplay went from
            // 30.0 to 38.8 fps median (never under 33.5 there), busy scenes from 30.0 to 31.7, the picture the same.
            // The two stops with 60 (issue #9) were PCs short of memory for programs: 60 only with 30 GB of RAM or
            // more and 12 processor threads or more.
            // v0.8.2 (user's choice, 2026-11-30): a steady 30 is recommended for everyone; 60 raises light scenes
            // only and makes the rate swing between them and busy ones.
            picks.Add(new KeyValuePair<string, string>("fps", "title"));
            if (ram >= 30 && threads >= 12) notes.Add("Frame rate 30, steady. 60 can be chosen by hand: more frames in light scenes (about 39 fps tested), busy city scenes stay near 20-30, so the rate swings.");
            else notes.Add("Frame rate 30, steady (60 also needs 30 GB of RAM and 12 processor threads or more).");
            picks.Add(new KeyValuePair<string, string>("vram", "auto"));
            picks.Add(new KeyValuePair<string, string>("textures", "auto"));
            picks.Add(new KeyValuePair<string, string>("ambient", "0.8"));
            // v0.8.2 fixed the water's dark blocks: its lighting is on again for everyone.
            picks.Add(new KeyValuePair<string, string>("water", "light"));
            if (card.Amd) notes.Add("AMD card: no DLSS; the game's own FidelityFX upscaling is used. AMD FSR 3 frame generation can be turned on by hand (smoother, some artefacts in rain and on edges).");
            if (generate) notes.Add("Frame rate 30 with Frame Generation: 60 frames a second are shown.");
            if (ram > 0 && ram < 30) notes.Add(string.Format("{0:0} GB of RAM: the tested PC has 32 GB, and the game uses about 48 GB of memory in all. The page file must cover the rest (Play warns when it cannot).", ram));
            if (threads < 12) notes.Add(string.Format("{0} processor threads (tested: 16): the processor is the limit in busy scenes, expect under 30 fps there.", threads));
            return picks;
        }

        // Shows what was found and what would change, and sets it if the user agrees. Whether anything was set.
        // `quiet`: nothing is shown when the settings are the recommended ones already (the first start's look).
        public static bool Ask(IWin32Window owner, Store store, Card card, bool quiet)
        {
            string found;
            List<string> notes = new List<string>();
            List<KeyValuePair<string, string>> picks = For(store, card, out found, notes);
            Opt[] options = Settings.Options(card);
            StringBuilder text = new StringBuilder();
            text.Append("Found on this PC\n").Append(found).Append("\n\nRecommended\n");
            int changes = 0;
            foreach (KeyValuePair<string, string> pick in picks)
            {
                Opt o = Array.Find(options, delegate(Opt x) { return x.Key == pick.Key; });
                if (o == null) continue;
                int to = Array.IndexOf(o.Values, pick.Value), from = Array.IndexOf(o.Values, store.Get(o.Key, o.Otherwise));
                if (to < 0) continue;
                text.Append(o.Label).Append(": ").Append(o.Names[to]);
                if (from != to) { changes++; text.Append("   (now: ").Append(from < 0 ? "?" : o.Names[from]).Append(")"); }
                text.Append("\n");
            }
            if (notes.Count > 0)
            {
                text.Append("\nNotes\n");
                foreach (string note in notes) text.Append("- ").Append(note).Append("\n");
            }
            text.Append("\nMeasured on one PC (RTX 4070 SUPER 12 GB, 1440p). For other hardware these are rules, not test results.");
            if (changes == 0)
            {
                if (quiet) return false;
                MessageBox.Show(owner, text + "\n\nThe settings are these already.", "Recommended settings", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            if (MessageBox.Show(owner, text + string.Format("\n\nSet {0}?", changes == 1 ? "this 1 setting" : "these " + changes + " settings"),
                    "Recommended settings", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return false;
            foreach (KeyValuePair<string, string> pick in picks) store.Set(pick.Key, pick.Value);
            store.Save();
            return true;
        }
    }

    // Display scaling (issue #38). The forms are laid out by hand in pixels of a 96-DPI screen, while their
    // fonts, given in points, grow with the display's scaling; at 150 % the text no longer fitted its places.
    // Each form's finished layout is scaled once by the display's DPI before it is shown (WinForms' own
    // automatic scaling is off, so nothing is scaled twice). FOXHOUND_TEST_DPI=<dpi> lays the windows out as
    // at that DPI on any screen (fonts made bigger to match), to check them without changing Windows.
    static class Scaling
    {
        static readonly float screen = ScreenDpi();
        public static readonly float Dpi = TestDpi() > 0 ? TestDpi() : screen;

        static float ScreenDpi()
        {
            try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX > 0 ? g.DpiX : 96f; }
            catch (Exception) { return 96f; }
        }

        static float TestDpi()
        {
            float v;
            string t = Environment.GetEnvironmentVariable("FOXHOUND_TEST_DPI");
            return t != null && float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v >= 72f && v <= 480f ? v : 0f;
        }

        // A font of `points` as it looks at Dpi (the screen's own unless testing).
        public static Font Font(string name, float points)
        {
            return new Font(name, points * Dpi / screen);
        }

        public static void Fit(Form f)
        {
            float k = Dpi / 96f;
            if (Math.Abs(k - 1f) < 0.01f) return;
            Point at = f.Location;
            Size before = f.ClientSize;
            f.Scale(new SizeF(k, k));
            f.Location = at;
            // Windows keeps a window within the screen: what does not fit is reached by scrolling.
            Size full = new Size((int)Math.Round(before.Width * k), (int)Math.Round(before.Height * k));
            Rectangle work = Screen.FromPoint(at).WorkingArea;
            int chromeW = f.Width - f.ClientSize.Width, chromeH = f.Height - f.ClientSize.Height;
            if (full.Width + chromeW > work.Width || full.Height + chromeH > work.Height)
            {
                f.Size = new Size(Math.Min(full.Width + chromeW, work.Width), Math.Min(full.Height + chromeH, work.Height));
                f.AutoScroll = true;
                f.AutoScrollMinSize = full;
            }
        }
    }

    class ScaledForm : Form
    {
        bool fitted;
        static Icon icon;

        public ScaledForm()
        {
            try { if (icon == null) icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); Icon = icon; }
            catch (Exception) { }
        }

        protected override void OnLoad(EventArgs e)
        {
            if (!fitted) { fitted = true; Scaling.Fit(this); }
            base.OnLoad(e);
        }
    }

    static class Theme
    {
        // Vesper's "Studio Crimson" (github.com/monte-alt/vesper, its in-game panel's tokens).
        public static readonly Color Back = Color.FromArgb(16, 18, 22);
        public static readonly Color Panel = Color.FromArgb(22, 25, 31);
        public static readonly Color Text = Color.FromArgb(242, 243, 245);
        public static readonly Color Dim = Color.FromArgb(156, 161, 172);
        public static readonly Color Accent = Color.FromArgb(220, 62, 66);
        public static readonly Color AccentSoft = Color.FromArgb(244, 122, 126);
        public static readonly Color AccentFill = Color.FromArgb(36, 18, 22);
        public static readonly Color Border = Color.FromArgb(56, 62, 74);
        public static readonly Color Good = Color.FromArgb(46, 194, 126);
        public static readonly Color Warn = Color.FromArgb(229, 165, 10);
        public static readonly Color Bad = Color.FromArgb(240, 82, 82);
        public static readonly Color Track = Color.FromArgb(29, 33, 41);
        public static readonly Font Body = Scaling.Font("Segoe UI", 9.5f);
        public static readonly Font Small = Scaling.Font("Segoe UI", 8.5f);
        public static readonly Font Head = Scaling.Font("Segoe UI Semibold", 17f);

        public static Button Button(string text, bool accent)
        {
            Button b = new Button();
            b.UseMnemonic = false; b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = accent ? Accent : Border;
            b.FlatAppearance.MouseOverBackColor = accent ? AccentSoft : AccentFill;
            b.BackColor = accent ? Accent : Panel;
            b.ForeColor = accent ? Color.White : Text;
            b.Font = accent ? Scaling.Font("Segoe UI Semibold", 10.5f) : Body;
            b.Height = 34;
            return b;
        }

        // A thin crimson strip along the top of a window, as Vesper's.
        public static Panel Strip(int width)
        {
            Panel p = new Panel();
            p.BackColor = Accent; p.Location = new Point(0, 0); p.Size = new Size(width, 4);
            return p;
        }

        public static Label Label(string text, Font font, Color color)
        {
            Label l = new Label();
            l.UseMnemonic = false; l.Text = text; l.Font = font; l.ForeColor = color; l.BackColor = Color.Transparent; l.AutoSize = true;
            return l;
        }
    }

    // The rows of options: a label, a list, and (in the F1 menu) when a change takes effect.
    class OptionsPanel : Panel
    {
        readonly Store store;
        readonly Card card;
        readonly Opt[] options;
        readonly Dictionary<string, ComboBox> boxes = new Dictionary<string, ComboBox>();
        readonly Dictionary<string, string> atStart = new Dictionary<string, string>();
        bool filling;
        public Label Hint;
        public event Action<Opt> Changed;

        public OptionsPanel(Store store, Card card, bool menu, int width)
        {
            this.store = store; this.card = card;
            options = Settings.Options(card);
            BackColor = Theme.Back;
            Width = width;
            int y = 0, labelWidth = 130, tagWidth = menu ? 96 : 0;
            foreach (Opt o in options)
            {
                Label l = Theme.Label(o.Label, Theme.Body, Theme.Text);
                l.Location = new Point(0, y + 5);
                Controls.Add(l);
                ComboBox c = new ComboBox();
                c.DropDownStyle = ComboBoxStyle.DropDownList;
                c.FlatStyle = FlatStyle.Flat;
                c.BackColor = Theme.Panel; c.ForeColor = Theme.Text; c.Font = Theme.Body;
                c.Location = new Point(labelWidth, y);
                c.Width = width - labelWidth - tagWidth - (menu ? 10 : 0);
                c.Items.AddRange(o.Names);
                c.Tag = o;
                c.SelectedIndexChanged += OnPick;
                c.Enter += delegate(object sender, EventArgs e) { ShowHint((Opt)((ComboBox)sender).Tag); };
                Controls.Add(c);
                boxes[o.Key] = c;
                if (menu)
                {
                    Label tag = Theme.Label(o.Live ? "at once" : "after restart", Theme.Small, o.Live ? Theme.Good : Theme.Accent);
                    tag.Location = new Point(width - tagWidth, y + 6);
                    Controls.Add(tag);
                }
                y += 32;
            }
            Hint = new Label();
            Hint.Font = Theme.Small; Hint.ForeColor = Theme.Dim; Hint.BackColor = Theme.Back;
            Hint.Location = new Point(0, y + 4);
            Hint.Size = new Size(width, 64);
            Controls.Add(Hint);
            Height = y + 72;
            Fill();
            foreach (Opt o in options) atStart[o.Key] = store.Get(o.Key, o.Otherwise);
        }

        // Selections from the store; lists that cannot apply are greyed.
        public void Fill()
        {
            filling = true;
            foreach (Opt o in options)
            {
                ComboBox c = boxes[o.Key];
                int at = Array.IndexOf(o.Values, store.Get(o.Key, o.Otherwise));
                c.SelectedIndex = at < 0 ? Array.IndexOf(o.Values, o.Otherwise) : at;
            }
            bool dlss = Settings.DlssUsable(store, card);
            boxes["dlss"].Enabled = dlss;
            // (Lossless Scaling needs no DLSS: the choice stays open on every card.)
            boxes["framegen"].Enabled = true;
            boxes["build"].Enabled = Settings.DiagThere();
            filling = false;
        }

        // The options changed since this panel was made that need a restart.
        public int WaitingForRestart()
        {
            int n = 0;
            foreach (Opt o in options)
                if (!o.Live && atStart[o.Key] != store.Get(o.Key, o.Otherwise)) n++;
            return n;
        }

        void ShowHint(Opt o)
        {
            string more = "";
            if (o.Key == "dlss" && !Settings.DlssUsable(store, card) || o.Key == "framegen" && !Settings.DlssUsable(store, card) && store.Get("framegen", "0") != "lossless")
                more = Settings.SeriesS(store) ? " (Not with the Series S profile.)"
                    : !card.Nvidia && card.Gb > 0 ? " (No NVIDIA card found.)" : " (Set the Streamline folder in the launcher window first.)";
            Hint.Text = o.Hint + more;
        }

        void OnPick(object sender, EventArgs e)
        {
            if (filling) return;
            ComboBox c = (ComboBox)sender;
            Opt o = (Opt)c.Tag;
            if (c.SelectedIndex < 0) return;
            store.Set(o.Key, o.Values[c.SelectedIndex]);
            // Frame generation of AMD's or Lossless Scaling's with DLSS Quality froze the development PC; with Balanced not.
            string fgNow = store.Get("framegen", "0"), dlssNow = store.Get("dlss", "balanced");
            if (o.Key == "framegen" && (fgNow == "fsr" || fgNow == "lossless") && (dlssNow == "quality" || dlssNow == "dlaa")) store.Set("dlss", "balanced");
            store.Save();
            Fill();
            ShowHint(o);
            if (Changed != null) Changed(o);
        }
    }

    class SmoothBar : Control
    {
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer();
        ProgressBarStyle style = ProgressBarStyle.Continuous;
        int value, maximum = 100;
        double shown;     // the fill drawn, 0..1, eased toward value / maximum
        float phase;      // the band's place while the end is not known

        public SmoothBar()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            tick.Interval = 15;
            tick.Tick += delegate { Step(); };
        }

        public ProgressBarStyle Style { get { return style; } set { style = value; Wake(); } }
        public int Maximum { get { return maximum; } set { maximum = Math.Max(1, value); Wake(); } }
        public int Value { get { return value; } set { this.value = Math.Max(0, Math.Min(value, maximum)); Wake(); } }

        void Wake() { if (!tick.Enabled) tick.Start(); Invalidate(); }

        void Step()
        {
            if (style == ProgressBarStyle.Marquee) { phase = (phase + 0.012f) % 1.5f; Invalidate(); return; }
            double target = (double)value / maximum;
            if (Math.Abs(target - shown) < 0.001) { shown = target; tick.Stop(); }
            else shown += (target - shown) * 0.2;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Track);
            using (SolidBrush fill = new SolidBrush(Theme.Accent))
            {
                if (style == ProgressBarStyle.Marquee)
                {
                    float band = Width * 0.3f, left = (phase - 0.3f) * Width / 1.2f;
                    e.Graphics.FillRectangle(fill, left, 0, band, Height);
                }
                else e.Graphics.FillRectangle(fill, 0, 0, (float)(Width * shown), Height);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tick.Dispose();
            base.Dispose(disposing);
        }
    }

    class LoadingForm : ScaledForm
    {
        readonly Label stage, detail;
        readonly SmoothBar bar;
        readonly Button skip;
        public event Action Cancelled, Skipped;

        public LoadingForm()
        {
            Text = "Foxhound";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ControlBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(560, 236);
            Label head = Theme.Label("Getting ready", Theme.Head, Theme.Text);
            head.Location = new Point(24, 18);
            stage = Theme.Label("", Theme.Body, Theme.Text);
            stage.Location = new Point(26, 66);
            bar = new SmoothBar();
            bar.Location = new Point(26, 94); bar.Size = new Size(508, 14);
            bar.Style = ProgressBarStyle.Marquee;
            detail = new Label();
            detail.Font = Theme.Small; detail.ForeColor = Theme.Dim;
            detail.Location = new Point(26, 114); detail.Size = new Size(508, 66);
            Button cancel = Theme.Button("Cancel", false);
            cancel.Location = new Point(444, 186); cancel.Width = 90;
            cancel.Click += delegate { if (Cancelled != null) Cancelled(); };
            skip = Theme.Button("Skip: compile while playing", false);
            skip.Location = new Point(236, 186); skip.Width = 198;
            skip.Visible = false;
            skip.Click += delegate { skip.Enabled = false; if (Skipped != null) Skipped(); };
            Controls.AddRange(new Control[] { head, stage, bar, detail, skip, cancel });
        }

        // done < 0 or total <= 0: no known end (the bar runs to and fro).
        // The pipelines can be left to the run (it compiles what is missing while playing).
        public void CanSkip(bool can) { skip.Visible = can; skip.Enabled = can; }

        public void Show_(string stageText, string detailText, int done, int total)
        {
            stage.Text = stageText;
            detail.Text = detailText;
            if (total > 0 && done >= 0)
            {
                bar.Style = ProgressBarStyle.Continuous;
                bar.Maximum = total; bar.Value = Math.Min(done, total);
            }
            else bar.Style = ProgressBarStyle.Marquee;
        }
    }

    // The settings while playing (F1).
    // The keyboard and mouse controls: %LOCALAPPDATA%\foxhound\controls.txt. The game reads it
    // (VICTORY_CONTROLS_FILE) when it starts and again within half a second of every change.
    // Lines "<function> <key> <key>" (virtual keys in hex, 0 for none), "mouse 0|1",
    // "sensitivity <x>", "invert_y 0|1", "deadzone <x>". A gamepad works beside them.
    class ControlSet
    {
        public static readonly string FilePath = Path.Combine(Store.Dir, "controls.txt");
        public static readonly string[] Names = {
            "menu", "view", "a", "b", "x", "y", "up", "down", "left", "right", "lb", "rb",
            "ls", "rs", "lt", "rt", "move_up", "move_down", "move_left", "move_right",
            "look_up", "look_down", "look_left", "look_right",
        };
        public static readonly string[] Labels = {
            "Menu (Start)", "View (Back)", "A", "B", "X", "Y", "D-pad up", "D-pad down", "D-pad left", "D-pad right",
            "Left bumper (LB)", "Right bumper (RB)", "Left stick click (LS)", "Right stick click (RS)",
            "Left trigger (LT)", "Right trigger (RT)", "Move forward", "Move back", "Move left", "Move right",
            "Look up", "Look down", "Look left", "Look right",
        };
        // The same as the game's own defaults (gameinput.rs, FUNCTIONS).
        static readonly int[] Defaults = {
            0x1B, 0, 0x09, 0, 0x0D, 0x20, 0x08, 0, 0x58, 0, 0x59, 0, 0x26, 0, 0x28, 0, 0x25, 0, 0x27, 0,
            0x51, 0, 0x45, 0, 0x46, 0x10, 0x48, 0x04, 0x5A, 0x02, 0x43, 0x01,
            0x57, 0, 0x53, 0, 0x41, 0, 0x44, 0, 0x49, 0, 0x4B, 0, 0x4A, 0, 0x4C, 0,
        };
        public readonly int[] Keys = new int[48];
        public bool Mouse = true;
        public double Sensitivity = 1.0;
        public bool InvertY;
        public double Deadzone = 0.2;

        public ControlSet() { Reset(); }

        public void Reset()
        {
            Array.Copy(Defaults, Keys, Keys.Length);
            Mouse = true; Sensitivity = 1.0; InvertY = false; Deadzone = 0.2;
        }

        public static ControlSet Load()
        {
            ControlSet c = new ControlSet();
            if (!File.Exists(FilePath)) return c;
            try
            {
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string[] w = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (w.Length < 2) continue;
                    double v;
                    if (w[0] == "mouse") c.Mouse = w[1] != "0";
                    else if (w[0] == "invert_y") c.InvertY = w[1] == "1";
                    else if (w[0] == "sensitivity" && double.TryParse(w[1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) c.Sensitivity = v;
                    else if (w[0] == "deadzone" && double.TryParse(w[1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) c.Deadzone = v;
                    else
                    {
                        int i = Array.IndexOf(Names, w[0]);
                        if (i < 0) continue;
                        for (int k = 0; k < 2; k++)
                        {
                            int key = 0;
                            if (k + 1 < w.Length) int.TryParse(w[k + 1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out key);
                            c.Keys[2 * i + k] = key & 0xFF;
                        }
                    }
                }
            }
            catch (IOException) { }
            return c;
        }

        public void Save()
        {
            StringBuilder b = new StringBuilder();
            for (int i = 0; i < Names.Length; i++)
                b.AppendFormat(CultureInfo.InvariantCulture, "{0} {1:X2} {2:X2}\n", Names[i], Keys[2 * i], Keys[2 * i + 1]);
            b.AppendFormat(CultureInfo.InvariantCulture, "mouse {0}\nsensitivity {1:0.##}\ninvert_y {2}\ndeadzone {3:0.##}\n",
                Mouse ? 1 : 0, Sensitivity, InvertY ? 1 : 0, Deadzone);
            try { Directory.CreateDirectory(Store.Dir); File.WriteAllText(FilePath, b.ToString()); }
            catch (IOException) { }
        }

        public static string KeyName(int vk)
        {
            switch (vk)
            {
                case 0: return "-";
                case 0x01: return "Mouse left";
                case 0x02: return "Mouse right";
                case 0x04: return "Mouse middle";
                case 0x05: return "Mouse side 1";
                case 0x06: return "Mouse side 2";
                case 0x08: return "Backspace";
                case 0x09: return "Tab";
                case 0x0D: return "Enter";
                case 0x10: return "Shift";
                case 0x11: return "Ctrl";
                case 0x12: return "Alt";
                case 0x14: return "Caps Lock";
                case 0x1B: return "Esc";
                case 0x20: return "Space";
                case 0x21: return "Page Up";
                case 0x22: return "Page Down";
                case 0x23: return "End";
                case 0x24: return "Home";
                case 0x25: return "Left";
                case 0x26: return "Up";
                case 0x27: return "Right";
                case 0x28: return "Down";
                case 0x2D: return "Insert";
                case 0x2E: return "Delete";
            }
            if ((vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A)) return ((char)vk).ToString();
            if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60);
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
            return ((Keys)vk).ToString();
        }
    }

    // Keys and mouse buttons for each pad function, and the mouse's camera settings. Each change
    // is saved at once (a running game takes it within half a second).
    class ControlsForm : ScaledForm
    {
        readonly ControlSet set = ControlSet.Load();
        readonly Button[] cells = new Button[48];
        readonly Label hint;
        readonly CheckBox mouse, invert;
        readonly NumericUpDown sensitivity;
        Button listening;
        bool justBound;
        bool filling;   // (setting the boxes saves nothing)

        public ControlsForm(bool overGame)
        {
            Text = "Foxhound controls";
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            ShowInTaskbar = false; TopMost = overGame; KeyPreview = true;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Back; ForeColor = Theme.Text; Font = Theme.Body;
            AutoScaleMode = AutoScaleMode.None;
            Label head = Theme.Label("Controls: keyboard and mouse", Theme.Head, Theme.Text);
            head.Location = new Point(24, 16);
            hint = Theme.Label("Click a key, then press a key or a mouse button for it. Delete clears it. A gamepad works beside these.", Theme.Small, Theme.Dim);
            hint.Location = new Point(26, 54);
            Controls.AddRange(new Control[] { head, hint });
            for (int i = 0; i < 24; i++)
            {
                int col = i / 12, row = i % 12;
                int x = 24 + col * 440, y = 84 + row * 32;
                Label l = Theme.Label(ControlSet.Labels[i], Theme.Body, Theme.Text);
                l.Location = new Point(x, y + 6);
                Controls.Add(l);
                for (int k = 0; k < 2; k++)
                {
                    Button b = Theme.Button("", false);
                    b.Height = 28; b.Width = 118;
                    b.Location = new Point(x + 170 + k * 126, y);
                    b.Tag = 2 * i + k;
                    b.Click += delegate(object sender, EventArgs e) { Clicked((Button)sender); };
                    b.MouseDown += delegate(object sender, MouseEventArgs e) { Pressed((Button)sender, e); };
                    cells[2 * i + k] = b;
                    Controls.Add(b);
                }
            }
            int my = 84 + 12 * 32 + 14;
            mouse = new CheckBox(); mouse.Text = "The mouse turns the camera (the cursor is hidden over the game)";
            mouse.AutoSize = true; mouse.ForeColor = Theme.Text; mouse.Location = new Point(26, my);
            mouse.CheckedChanged += delegate { if (filling) return; set.Mouse = mouse.Checked; set.Save(); };
            Label sl = Theme.Label("Sensitivity", Theme.Body, Theme.Text);
            sl.Location = new Point(26, my + 34);
            sensitivity = new NumericUpDown();
            sensitivity.DecimalPlaces = 1; sensitivity.Increment = 0.1m; sensitivity.Minimum = 0.1m; sensitivity.Maximum = 5m;
            sensitivity.Width = 70; sensitivity.Location = new Point(110, my + 31);
            sensitivity.ValueChanged += delegate { if (filling) return; set.Sensitivity = (double)sensitivity.Value; set.Save(); };
            invert = new CheckBox(); invert.Text = "Invert vertical"; invert.AutoSize = true; invert.ForeColor = Theme.Text;
            invert.Location = new Point(210, my + 33);
            invert.CheckedChanged += delegate { if (filling) return; set.InvertY = invert.Checked; set.Save(); };
            Button defaults = Theme.Button("Defaults", false);
            defaults.Width = 120; defaults.Location = new Point(24 + 880 - 254, my + 26);
            defaults.Click += delegate { set.Reset(); set.Save(); Fill(); };
            Button done = Theme.Button("Done", true);
            done.Width = 120; done.Location = new Point(24 + 880 - 120, my + 26);
            done.Click += delegate { Close(); };
            Controls.AddRange(new Control[] { mouse, sl, sensitivity, invert, defaults, done });
            ClientSize = new Size(24 + 880 + 24, my + 26 + 34 + 20);
            Fill();
        }

        void Fill()
        {
            filling = true;
            for (int n = 0; n < 48; n++) cells[n].Text = ControlSet.KeyName(set.Keys[n]);
            mouse.Checked = set.Mouse;
            sensitivity.Value = Math.Max(sensitivity.Minimum, Math.Min(sensitivity.Maximum, (decimal)set.Sensitivity));
            invert.Checked = set.InvertY;
            filling = false;
        }

        void Clicked(Button b)
        {
            if (justBound) { justBound = false; return; }
            if (listening != null) listening.Text = ControlSet.KeyName(set.Keys[(int)listening.Tag]);
            listening = b;
            b.Text = "press a key...";
        }

        // While a key is being chosen, a mouse button pressed over it is the choice.
        void Pressed(Button b, MouseEventArgs e)
        {
            if (listening == null) return;
            int vk = e.Button == MouseButtons.Left ? 0x01 : e.Button == MouseButtons.Right ? 0x02 : e.Button == MouseButtons.Middle ? 0x04
                : e.Button == MouseButtons.XButton1 ? 0x05 : e.Button == MouseButtons.XButton2 ? 0x06 : 0;
            if (vk == 0) return;
            justBound = e.Button == MouseButtons.Left;
            Bind(vk);
        }

        void Bind(int vk)
        {
            int n = (int)listening.Tag;
            set.Keys[n] = vk;
            set.Save();
            listening.Text = ControlSet.KeyName(vk);
            listening = null;
            string also = "";
            for (int m = 0; m < 48; m++)
                if (vk != 0 && m != n && set.Keys[m] == vk) also += (also.Length > 0 ? ", " : "") + ControlSet.Labels[m / 2];
            hint.Text = also.Length > 0 ? ControlSet.KeyName(vk) + " is also: " + also + "." : "Saved.";
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (listening != null)
            {
                Keys k = keyData & System.Windows.Forms.Keys.KeyCode;
                if (k == System.Windows.Forms.Keys.F1 || k == System.Windows.Forms.Keys.F2)
                {
                    hint.Text = "F1 and F2 belong to the launcher (settings, frame capture).";
                    return true;
                }
                Bind(k == System.Windows.Forms.Keys.Delete ? 0 : (int)k & 0xFF);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    class MenuForm : ScaledForm
    {
        readonly OptionsPanel panel;
        readonly Label waiting;
        public event Action Back, Restart, Quit;
        public event Action<Opt> Changed;

        public MenuForm(Store store, Card card)
        {
            Text = "Foxhound settings";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false; TopMost = true; KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(680, 520);
            Padding = new Padding(1);
            Label head = Theme.Label("Settings", Theme.Head, Theme.Text);
            head.Location = new Point(28, 20);
            Label note = Theme.Label("F1 or Esc: back to the game. The game keeps running behind this menu.", Theme.Small, Theme.Dim);
            note.Location = new Point(30, 58);
            panel = new OptionsPanel(store, card, true, 624);
            panel.Location = new Point(28, 88);
            panel.Changed += delegate(Opt o) { Count(); if (Changed != null) Changed(o); };
            waiting = Theme.Label("", Theme.Small, Theme.Accent);
            waiting.Location = new Point(30, 88 + panel.Height + 2);
            Label other = Theme.Label("Game folder, Streamline folder and further switches: in the launcher window, after quitting.", Theme.Small, Theme.Dim);
            other.Location = new Point(30, 88 + panel.Height + 22);
            int by = 88 + panel.Height + 52;
            Button back = Theme.Button("Back to the game", true);
            back.Location = new Point(28, by); back.Width = 160;
            Button keys = Theme.Button("Controls", false);
            keys.Location = new Point(198, by); keys.Width = 130;
            keys.Click += delegate { using (ControlsForm f = new ControlsForm(true)) f.ShowDialog(this); };
            back.Click += delegate { if (Back != null) Back(); };
            Button restart = Theme.Button("Restart the game", false);
            restart.Location = new Point(338, by); restart.Width = 150;
            restart.Click += delegate
            {
                if (Ask("Restart the game now?\n\nSettings marked \"after restart\" take effect. Progress since the title's last save is lost.") && Restart != null) Restart();
            };
            Button quit = Theme.Button("Quit the game", false);
            quit.Location = new Point(498, by); quit.Width = 154;
            quit.Click += delegate
            {
                if (Ask("Quit the game?\n\nProgress since the title's last save is lost.") && Quit != null) Quit();
            };
            Controls.AddRange(new Control[] { head, note, panel, waiting, other, back, keys, restart, quit });
            ClientSize = new Size(680, by + 34 + 26);
            KeyDown += delegate(object sender, KeyEventArgs e) { if ((e.KeyCode == Keys.Escape || e.KeyCode == Keys.F1) && Back != null) Back(); };
            Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen p = new Pen(Theme.Accent)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            };
            Count();
        }

        bool Ask(string text)
        {
            return MessageBox.Show(this, text, "Foxhound", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        void Count()
        {
            int n = panel.WaitingForRestart();
            waiting.Text = n == 0 ? "" : n == 1 ? "1 changed setting takes effect after a restart of the game." : n + " changed settings take effect after a restart of the game.";
        }

        public void Refill() { panel.Fill(); Count(); }
    }

    // One line of the system prechecks: 0 good, 1 to look at, 2 stops the game.
    class Check
    {
        public int Level;
        public string Title, Detail;
        public Check(int level, string title, string detail) { Level = level; Title = title; Detail = detail; }
    }

    static class Prechecks
    {
        public static List<Check> Run(Store store, Card card, string here)
        {
            List<Check> c = new List<Check>();
            int build = 0;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    if (k != null) int.TryParse(Convert.ToString(k.GetValue("CurrentBuildNumber", "")), out build);
            }
            catch (Exception) { }
            if (build >= 22000) c.Add(new Check(0, "Windows 11", "Build " + build + "."));
            else if (D3d12Check.Missing(here)) c.Add(new Check(2, "Windows 10", "Direct3D 12 Agility SDK missing beside victory.exe: Play offers to download it."));
            else c.Add(new Check(1, "Windows 10", "Agility SDK found beside victory.exe. Windows 11 is recommended."));
            if (card.Gb <= 0) c.Add(new Check(1, "Graphics card", (card.Name.Length > 0 ? card.Name : "not found") + ": its memory could not be read."));
            else if (card.Gb >= 11) c.Add(new Check(0, "Graphics card", string.Format("{0}, {1:0} GB.", card.Name, card.Gb)));
            else c.Add(new Check(1, "Graphics card", string.Format("{0}, {1:0} GB: under 12 GB, use the Series S profile (1080p class).", card.Name, card.Gb)));
            double ram = MemoryCheck.RamGb();
            c.Add(new Check(ram >= 31 ? 0 : ram >= 15 ? 1 : 2, "Memory", string.Format("{0:0} GB of RAM{1}", ram, ram >= 31 ? "." : ": 32 GB is recommended.")));
            string page = MemoryCheck.Warning();
            c.Add(page == null ? new Check(0, "Page file", "Enough room to commit memory.") : new Check(1, "Page file", page));
            int hags = Recommended.GpuScheduling();
            c.Add(new Check(hags == 1 ? 0 : 1, "GPU scheduling (HAGS)", hags == 1 ? "On." : hags == 0 ? "Off: DLSS frame generation needs it (Settings > System > Display > Graphics)." : "Not known."));
            c.Add(File.Exists(Path.Combine(here, "victory.exe")) ? new Check(0, "Runtime", "victory.exe is beside the launcher.") : new Check(2, "Runtime", "victory.exe is not beside the launcher."));
            string exe = store.Get("game_exe", "");
            c.Add(exe.Length > 0 && File.Exists(exe) ? new Check(0, "Game folder", Path.GetDirectoryName(exe)) : new Check(2, "Game folder", "Not set: choose the folder with your own copy of the title."));
            string sl = Settings.StreamlineDir(store);
            if (sl.Length == 0) c.Add(new Check(1, "Streamline (DLSS)", "Not set: no DLSS or frame generation."));
            else
            {
                List<string> gone = StreamlineFiles.Missing(sl, true);
                string version = StreamlineFiles.Version(sl);
                if (gone.Count > 0) c.Add(new Check(1, "Streamline (DLSS)", "Missing: " + string.Join(", ", gone.ToArray()) + " (frame generation needs the last ones)."));
                else if (!version.StartsWith("2.14.", StringComparison.Ordinal)) c.Add(new Check(1, "Streamline (DLSS)", "Version " + version + "; Foxhound is tested with 2.14.16."));
                else c.Add(new Check(0, "Streamline (DLSS)", "Version " + version + ", DLSS and frame generation files there."));
            }
            string cache = Settings.CacheDir(store);
            if (cache.Length == 0) cache = Settings.DefaultCacheDir;
            try
            {
                double free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(cache))).AvailableFreeSpace / 1073741824.0;
                c.Add(new Check(free >= 20 ? 0 : 1, "Cache disk", string.Format("{0:0} GB free on {1}{2}", free, Path.GetPathRoot(Path.GetFullPath(cache)), free >= 20 ? "." : ": keep 20 GB or more.")));
            }
            catch (Exception) { c.Add(new Check(1, "Cache disk", "Its free space could not be read.")); }
            return c;
        }
    }

    // Vesper-style start: step 1 the system prechecks, step 2 building the shader and pipeline cache.
    class OnboardingForm : ScaledForm
    {
        public bool BuildCache;

        public OnboardingForm(List<Check> checks)
        {
            Text = "Foxhound";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            const int w = 620, x = 26;
            Panel one = new Panel(), two = new Panel();
            foreach (Panel p in new[] { one, two }) { p.Location = new Point(0, 4); p.BackColor = Theme.Back; }
            Label step = Theme.Label("STEP 1 OF 2", Theme.Small, Theme.AccentSoft);
            step.Location = new Point(x, 18);
            Label head = Theme.Label("System prechecks", Theme.Head, Theme.Text);
            head.Location = new Point(x, 36);
            one.Controls.AddRange(new Control[] { step, head });
            int y = 84, stops = 0;
            foreach (Check c in checks)
            {
                Color color = c.Level == 0 ? Theme.Good : c.Level == 1 ? Theme.Warn : Theme.Bad;
                if (c.Level == 2) stops++;
                Label dot = Theme.Label("\u25CF", Theme.Body, color);
                dot.Location = new Point(x, y);
                Label title = Theme.Label(c.Title, Scaling.Font("Segoe UI Semibold", 9.5f), Theme.Text);
                title.Location = new Point(x + 22, y);
                Label detail = new Label();
                detail.Text = c.Detail; detail.Font = Theme.Small; detail.ForeColor = Theme.Dim; detail.BackColor = Color.Transparent;
                detail.Location = new Point(x + 190, y + 1); detail.Size = new Size(w - 190, 32);
                one.Controls.AddRange(new Control[] { dot, title, detail });
                y += 34;
            }
            Label verdict = Theme.Label(stops == 0 ? "Ready. Yellow lines work, but are worth a look." : "Fix the red lines before playing.", Theme.Body, stops == 0 ? Theme.Good : Theme.Bad);
            verdict.Location = new Point(x, y + 4);
            Button next = Theme.Button("Continue", true);
            next.Location = new Point(x + w - 150, y + 34); next.Size = new Size(150, 38);
            Button close = Theme.Button("Close", false);
            close.Location = new Point(x + w - 260, y + 36); close.Width = 100;
            close.Click += delegate { Close(); };
            one.Controls.AddRange(new Control[] { verdict, next, close });
            one.Size = new Size(w + 2 * x, y + 90);

            Label step2 = Theme.Label("STEP 2 OF 2", Theme.Small, Theme.AccentSoft);
            step2.Location = new Point(x, 18);
            Label head2 = Theme.Label("Build cache", Theme.Head, Theme.Text);
            head2.Location = new Point(x, 36);
            Label text = new Label();
            text.Text = "Translates the title's shaders and compiles their pipelines now, with your settings, so the game starts without long stalls. " +
                "The first time it can take a long while. What is done is kept: stopping it and building again goes on from there, and only a driver update, " +
                "a new version or other settings bring work back.";
            text.Font = Theme.Body; text.ForeColor = Theme.Dim; text.BackColor = Color.Transparent;
            text.Location = new Point(x, 86); text.Size = new Size(w, 96);
            Button build = Theme.Button("Build cache now", true);
            build.Location = new Point(x + w - 180, 196); build.Size = new Size(180, 38);
            build.Click += delegate { BuildCache = true; Close(); };
            Button later = Theme.Button("Later", false);
            later.Location = new Point(x + w - 290, 198); later.Width = 100;
            later.Click += delegate { Close(); };
            two.Controls.AddRange(new Control[] { step2, head2, text, build, later });
            two.Size = new Size(w + 2 * x, 250);
            two.Visible = false;
            next.Click += delegate { one.Visible = false; two.Visible = true; ClientSize = new Size(w + 2 * x, two.Height + 4); AcceptButton = build; };
            Controls.AddRange(new Control[] { Theme.Strip(w + 2 * x), one, two });
            ClientSize = new Size(w + 2 * x, one.Height + 4);
            AcceptButton = next;
        }
    }

    // The crash report: the launcher's and the game's newest logs, the crash logs, and the prechecks, in one
    // ZIP on the desktop (nothing is sent anywhere).
    static class Report
    {
        public static string Make(List<Check> checks)
        {
            string zip = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "foxhound-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".zip");
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            using (ZipArchive a = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                Add(a, "launcher", Newest(Store.LogDir, "*", 5));
                Add(a, "game", Newest(Path.Combine(local, @"victory\logs"), "*.log", 3));
                string data = Path.Combine(local, @"victory\data");
                if (Directory.Exists(data))
                    foreach (string title in Directory.GetDirectories(data))
                    {
                        string crashes = Path.Combine(title, "crashes.log");
                        if (File.Exists(crashes)) Add(a, "crash", new[] { crashes });
                        Add(a, "crash", Newest(Path.Combine(title, "temp"), "*.crash.log", 3));
                    }
                StringBuilder sb = new StringBuilder();
                foreach (Check c in checks) sb.AppendLine((c.Level == 0 ? "[ok]   " : c.Level == 1 ? "[warn] " : "[stop] ") + c.Title + ": " + c.Detail);
                using (StreamWriter w = new StreamWriter(a.CreateEntry("prechecks.txt").Open())) w.Write(sb.ToString());
            }
            return zip;
        }

        static string[] Newest(string dir, string pattern, int n)
        {
            if (!Directory.Exists(dir)) return new string[0];
            List<FileInfo> files = new List<FileInfo>(new DirectoryInfo(dir).GetFiles(pattern));
            files.Sort(delegate(FileInfo p, FileInfo q) { return q.LastWriteTimeUtc.CompareTo(p.LastWriteTimeUtc); });
            List<string> out_ = new List<string>();
            for (int i = 0; i < files.Count && i < n; i++) out_.Add(files[i].FullName);
            return out_.ToArray();
        }

        static void Add(ZipArchive a, string folder, IEnumerable<string> files)
        {
            foreach (string f in files)
            {
                try
                {
                    using (FileStream from = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (Stream to = a.CreateEntry(folder + "/" + Path.GetFileName(f)).Open())
                        from.CopyTo(to);
                }
                catch (Exception) { }
            }
        }
    }

    // Backups of the saves into ZIPs in Documents\Foxhound: the saves folders of every data folder (data = profile 1,
    // data-profileN, and one set with DATA_DIR in Further switches). An entry is <label>/<title>/saves/...
    static class Saves
    {
        public static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "victory");
        public static readonly string BackupDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Foxhound");
        public const int AutoKept = 10;
        // VICTORY_DATA_DIR of the current settings ("" when not set).
        public static string Custom = "";

        // label, data folder
        static List<KeyValuePair<string, string>> Roots()
        {
            List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>();
            if (Directory.Exists(Root))
                foreach (string data in Directory.GetDirectories(Root, "data*"))
                {
                    string name = Path.GetFileName(data);
                    if (name == "data" || name.StartsWith("data-profile", StringComparison.OrdinalIgnoreCase)) list.Add(new KeyValuePair<string, string>(name, data));
                }
            if (Custom.Length > 0 && Directory.Exists(Custom))
            {
                string full = Path.GetFullPath(Custom).TrimEnd('\\');
                bool known = false;
                foreach (KeyValuePair<string, string> k in list) if (string.Equals(Path.GetFullPath(k.Value).TrimEnd('\\'), full, StringComparison.OrdinalIgnoreCase)) known = true;
                if (!known) list.Add(new KeyValuePair<string, string>("custom", full));
            }
            return list;
        }

        // label, saves folder
        static List<KeyValuePair<string, string>> Folders()
        {
            List<KeyValuePair<string, string>> found = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, string> root in Roots())
                foreach (string title in Directory.GetDirectories(root.Value))
                {
                    string saves = Path.Combine(title, "saves");
                    if (Directory.Exists(saves)) found.Add(new KeyValuePair<string, string>(root.Key, saves));
                }
            return found;
        }

        static string Name(string label)
        {
            if (label == "data") return "Profile 1";
            if (label == "custom") return "Your data folder (" + Custom + ")";
            return "Profile " + label.Substring(12);
        }

        public static string Describe()
        {
            List<KeyValuePair<string, string>> f = Folders();
            if (f.Count == 0) return "No saves yet.";
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, string> d in f)
                sb.AppendLine(Name(d.Key) + ": " + Directory.GetFiles(d.Value, "*", SearchOption.AllDirectories).Length + " files, last change " +
                    Directory.GetLastWriteTime(d.Value).ToString("g", CultureInfo.CurrentCulture));
            int autos = Directory.Exists(BackupDir) ? Directory.GetFiles(BackupDir, "auto-saves-*.zip").Length : 0;
            int hand = Directory.Exists(BackupDir) ? Directory.GetFiles(BackupDir, "saves-*.zip").Length : 0;
            sb.Append("Backups: " + hand + " made by hand, " + autos + " before launches (the last " + AutoKept + " are kept).");
            return sb.ToString();
        }

        public static string Backup(bool auto)
        {
            List<KeyValuePair<string, string>> f = Folders();
            if (f.Count == 0) throw new IOException("there are no saves to back up");
            Directory.CreateDirectory(BackupDir);
            string zip = Path.Combine(BackupDir, (auto ? "auto-saves-" : "saves-") + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".zip");
            using (ZipArchive a = ZipFile.Open(zip, ZipArchiveMode.Create))
                foreach (KeyValuePair<string, string> d in f)
                {
                    string root = Path.GetDirectoryName(Path.GetDirectoryName(d.Value));
                    foreach (string file in Directory.GetFiles(d.Value, "*", SearchOption.AllDirectories))
                    {
                        using (FileStream from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        using (Stream to = a.CreateEntry(d.Key + "/" + file.Substring(root.Length + 1).Replace('\\', '/')).Open())
                            from.CopyTo(to);
                    }
                }
            if (auto)
            {
                string[] old = Directory.GetFiles(BackupDir, "auto-saves-*.zip");
                Array.Sort(old, StringComparer.Ordinal);
                for (int n = 0; n < old.Length - AutoKept; n++) { try { File.Delete(old[n]); } catch (IOException) { } }
            }
            return zip;
        }

        // Puts a backup's files back, over the ones there, into the data folders of the same labels now. Only
        // <label>/<title>/saves/... entries are taken, and none may lead out of its data folder.
        public static int Restore(string zip)
        {
            Dictionary<string, string> roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> k in Roots()) roots[k.Key] = k.Value;
            int n = 0;
            using (ZipArchive a = ZipFile.OpenRead(zip))
                foreach (ZipArchiveEntry e in a.Entries)
                {
                    if (e.Name.Length == 0) continue;
                    string[] parts = e.FullName.Replace('\\', '/').Split('/');
                    if (parts.Length < 4 || parts[2] != "saves") continue;
                    string label = parts[0], root;
                    if (!roots.TryGetValue(label, out root))
                    {
                        if (label != "data" && !Regex.IsMatch(label, "^data-profile[2-9]$")) continue;
                        root = Path.Combine(Root, label);
                    }
                    root = Path.GetFullPath(root).TrimEnd('\\') + "\\";
                    string to = Path.GetFullPath(Path.Combine(root, string.Join("\\", parts, 1, parts.Length - 1)));
                    if (!to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    e.ExtractToFile(to, true);
                    n++;
                }
            return n;
        }
    }

    // What a run's log says: how long, its frame rate once the window showed, and how it ended.
    class RunInfo
    {
        public string File = "", Console = "", Dlss = "", End = "", Advice = "";
        public DateTime Start;
        public double Minutes, Fps, Low;
        public int Level;     // 0 ended normally, 1 stopped without a clean end, 2 crashed
        public int Bench;     // minutes of a benchmark run, else 0

        // Text in the log, what it means, what to do.
        static readonly string[][] Causes =
        {
            new string[] { "Failed to allocate upload buffer", "Out of memory (upload buffer).", "Use the Series S profile and 30 fps, close other programs, keep the page file automatic." },
            new string[] { "E_OUTOFMEMORY", "Out of memory.", "Use the Series S profile and 30 fps, close other programs, keep the page file automatic." },
            new string[] { "out of memory", "Out of memory.", "Use the Series S profile and 30 fps, close other programs, keep the page file automatic." },
            new string[] { "DEVICE_REMOVED", "The graphics driver reset (device removed).", "Update the driver; try frame generation off, DLSS Balanced or the Series S profile." },
            new string[] { "device removed", "The graphics driver reset (device removed).", "Update the driver; try frame generation off, DLSS Balanced or the Series S profile." },
            new string[] { "DEVICE_HUNG", "The graphics card stopped answering (device hung).", "Update the driver; try frame generation off, DLSS Balanced or the Series S profile." },
            new string[] { "panicked at", "The layer stopped on an internal error.", "Make a crash report ZIP (Logs & help) and send it with what you were doing." },
        };

        public static RunInfo Read(string path)
        {
            RunInfo r = new RunInfo();
            r.File = Path.GetFileName(path);
            DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path).Replace("foxhound-", ""), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out r.Start);
            DateTime first = DateTime.MinValue, last = DateTime.MinValue, shown = DateTime.MinValue;
            List<double> fps = new List<double>();
            string[] cause = null;
            string error = null;
            bool ended = false, dlss = false;
            using (StreamReader rd = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                string line;
                while ((line = rd.ReadLine()) != null)
                {
                    if (line.StartsWith("# launcher ", StringComparison.Ordinal))
                    {
                        Match m = Regex.Match(line, @"console=([\w-]+)");
                        if (m.Success) r.Console = m.Groups[1].Value == "series-s" ? "Series S" : "Series X";
                        m = Regex.Match(line, @"VICTORY_DLSS_MODE=(\S+)");
                        dlss = line.Contains("VICTORY_DLSS=1");
                        r.Dlss = dlss ? (m.Success ? m.Groups[1].Value : "on") + (line.Contains("VICTORY_FRAMEGEN=1") ? " + FG" : "") : "off";
                        m = Regex.Match(line, @"; bench=(\d+)");
                        if (m.Success) r.Bench = int.Parse(m.Groups[1].Value);
                        continue;
                    }
                    if (line.StartsWith("# window shown ", StringComparison.Ordinal))
                    {
                        DateTime.TryParse(line.Substring(15), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out shown);
                        continue;
                    }
                    DateTime ts = DateTime.MinValue;
                    if (line.Length > 27 && line[4] == '-' && line[10] == 'T' && line[26] == 'Z' &&
                        DateTime.TryParseExact(line.Substring(0, 26), "yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out ts))
                    {
                        if (first == DateTime.MinValue) first = ts;
                        last = ts;
                    }
                    if (ts != DateTime.MinValue && line.IndexOf(" fps, ", StringComparison.Ordinal) > 0)
                    {
                        Match m = Regex.Match(line, @"victory_gpu::host: ([\d.]+) fps, ");
                        DateTime from = shown != DateTime.MinValue ? shown.AddSeconds(30) : first.AddSeconds(60);
                        if (m.Success && ts >= from) fps.Add(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
                    }
                    if (line.IndexOf("ending the title", StringComparison.Ordinal) >= 0 || line.IndexOf("host pipeline library saved", StringComparison.Ordinal) >= 0) ended = true;
                    if (line.StartsWith("Error: ", StringComparison.Ordinal)) error = line.Substring(7);
                    // Only error lines and panics: an INFO line can mention memory in passing.
                    if (cause == null && (line.IndexOf(" ERROR ", StringComparison.Ordinal) >= 0 || line.StartsWith("Error", StringComparison.Ordinal) || line.IndexOf("panicked", StringComparison.Ordinal) >= 0))
                        foreach (string[] c in Causes)
                            if (line.IndexOf(c[0], StringComparison.OrdinalIgnoreCase) >= 0) { cause = c; break; }
                }
            }
            if (first != DateTime.MinValue) r.Minutes = (last - first).TotalMinutes;
            if (fps.Count > 0)
            {
                double sum = 0;
                foreach (double f in fps) sum += f;
                r.Fps = sum / fps.Count;
                fps.Sort();
                r.Low = fps[fps.Count / 20];
            }
            if (cause != null) { r.Level = 2; r.End = cause[1]; r.Advice = cause[2]; }
            else if (error != null) { r.Level = 2; r.End = "Error: " + error; r.Advice = "Make a crash report ZIP (Logs & help) and send it with what you were doing."; }
            else if (ended) r.End = "Ended normally.";
            else { r.Level = 1; r.End = "Stopped without a clean end (closed by force, or a crash with no message)."; r.Advice = "If it crashed: a crash report ZIP (Logs & help) helps."; }
            return r;
        }

        // Self-check, run with --selftest.
        public static void Test()
        {
            string dir = Path.Combine(Path.GetTempPath(), "foxhound-selftest");
            Directory.CreateDirectory(dir);
            string f = Path.Combine(dir, "foxhound-20261202-110910.log");
            System.IO.File.WriteAllText(f, "# launcher 0.8.2.0; console=series-s; switches: VICTORY_DLSS=1 VICTORY_DLSS_MODE=performance VICTORY_FRAMEGEN=1; bench=5\n" +
                "2026-12-02T10:00:00.000000Z  INFO a: start\n# window shown 2026-12-02T10:00:10.0000000Z\n" +
                "2026-12-02T10:00:20.000000Z  INFO victory_gpu::host: 10.0 fps, 1 ms\n" +
                "2026-12-02T10:01:00.000000Z  INFO victory_gpu::host: 30.0 fps, 1 ms\n" +
                "2026-12-02T10:02:00.000000Z  INFO victory_gpu::host: 40.0 fps, 1 ms\n" +
                "Error: Failed to allocate upload buffer\n");
            RunInfo r = Read(f);
            if (r.Console != "Series S" || r.Dlss != "performance + FG" || r.Bench != 5 || Math.Abs(r.Fps - 35) > 0.01 || r.Low != 30 || r.Level != 2 || Math.Abs(r.Minutes - 2) > 0.01 || r.Start.Hour != 11)
                throw new Exception("RunInfo.Read");
            Directory.Delete(dir, true);
        }

        public string Line()
        {
            return string.Join("\t", new string[] { File, Start.Ticks.ToString(CultureInfo.InvariantCulture), Minutes.ToString("0.0", CultureInfo.InvariantCulture),
                Fps.ToString("0.0", CultureInfo.InvariantCulture), Low.ToString("0.0", CultureInfo.InvariantCulture), Console, Dlss, Level.ToString(CultureInfo.InvariantCulture),
                End.Replace("\t", " "), Advice.Replace("\t", " "), Bench.ToString(CultureInfo.InvariantCulture) });
        }

        public static RunInfo Parse(string line)
        {
            string[] f = line.Split('\t');
            if (f.Length < 11) return null;
            RunInfo r = new RunInfo();
            long ticks;
            r.File = f[0];
            if (long.TryParse(f[1], out ticks)) r.Start = new DateTime(ticks);
            double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out r.Minutes);
            double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out r.Fps);
            double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out r.Low);
            r.Console = f[5]; r.Dlss = f[6];
            int.TryParse(f[7], out r.Level);
            r.End = f[8]; r.Advice = f[9];
            int.TryParse(f[10], out r.Bench);
            return r;
        }
    }

    // Every run read from the logs (the logs themselves are only kept 8 runs), newest first.
    static class History
    {
        static readonly string FilePath = Path.Combine(Store.Dir, "history.txt");
        static readonly object gate = new object();

        // skip: a log still being written.
        public static List<RunInfo> Update(string skip)
        {
            lock (gate)
            {
                List<RunInfo> runs = new List<RunInfo>();
                HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (File.Exists(FilePath))
                    foreach (string line in File.ReadAllLines(FilePath))
                    {
                        RunInfo r = RunInfo.Parse(line);
                        if (r != null && known.Add(r.File)) runs.Add(r);
                    }
                List<string> added = new List<string>();
                if (Directory.Exists(Store.LogDir))
                    foreach (string log in Directory.GetFiles(Store.LogDir, "foxhound-*.log"))
                    {
                        if (known.Contains(Path.GetFileName(log)) || (skip != null && string.Equals(log, skip, StringComparison.OrdinalIgnoreCase))) continue;
                        try { RunInfo r = RunInfo.Read(log); runs.Add(r); added.Add(r.Line()); }
                        catch (IOException) { }
                    }
                if (added.Count > 0) { Directory.CreateDirectory(Store.Dir); File.AppendAllLines(FilePath, added); }
                runs.Sort(delegate(RunInfo a, RunInfo b) { return b.Start.CompareTo(a.Start); });
                return runs;
            }
        }
    }

    // NVIDIA's Streamline files the layer loads for DLSS and DLSS Frame Generation.
    static class StreamlineFiles
    {
        static readonly string[] Dlss = { "sl.interposer.dll", "sl.common.dll", "sl.dlss.dll", "nvngx_dlss.dll" };
        static readonly string[] Fg = { "sl.dlss_g.dll", "nvngx_dlssg.dll", "sl.reflex.dll", "sl.pcl.dll" };

        public static List<string> Missing(string dir, bool fg)
        {
            List<string> gone = new List<string>();
            foreach (string f in Dlss) if (!File.Exists(Path.Combine(dir, f))) gone.Add(f);
            if (fg) foreach (string f in Fg) if (!File.Exists(Path.Combine(dir, f))) gone.Add(f);
            return gone;
        }

        public static string Version(string dir)
        {
            try
            {
                FileVersionInfo v = FileVersionInfo.GetVersionInfo(Path.Combine(dir, "sl.interposer.dll"));
                return v.FileMajorPart + "." + v.FileMinorPart + "." + v.FileBuildPart;
            }
            catch (Exception) { return ""; }
        }
    }

    // Named sets of the settings' lists and Further switches, in %LOCALAPPDATA%\foxhound\presets.
    static class Presets
    {
        static readonly string Dir = Path.Combine(Store.Dir, "presets");

        public static string[] Names()
        {
            if (!Directory.Exists(Dir)) return new string[0];
            string[] files = Directory.GetFiles(Dir, "*.ini");
            for (int n = 0; n < files.Length; n++) files[n] = Path.GetFileNameWithoutExtension(files[n]);
            Array.Sort(files, StringComparer.CurrentCultureIgnoreCase);
            return files;
        }

        static List<string> Keys(Card card)
        {
            List<string> keys = new List<string>();
            foreach (Opt o in Settings.Options(card)) keys.Add(o.Key);
            keys.Add("extra");
            return keys;
        }

        public static string Clean(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c.ToString(), "");
            return name.Trim();
        }

        public static void Save(string name, Store store, Card card)
        {
            Directory.CreateDirectory(Dir);
            List<string> lines = new List<string>();
            foreach (string k in Keys(card))
                if (store.Has(k)) lines.Add(k + "=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(store.Get(k, ""))));
            File.WriteAllLines(Path.Combine(Dir, name + ".ini"), lines);
        }

        public static void Load(string name, Store store, Card card)
        {
            List<string> keys = Keys(card);
            foreach (string line in File.ReadAllLines(Path.Combine(Dir, name + ".ini")))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0 || !keys.Contains(line.Substring(0, eq))) continue;
                try { store.Set(line.Substring(0, eq), Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(eq + 1)))); }
                catch (FormatException) { }
            }
            store.Save();
        }

        public static void Delete(string name) { File.Delete(Path.Combine(Dir, name + ".ini")); }
    }

    // A one-line question.
    class AskForm : ScaledForm
    {
        readonly TextBox box = new TextBox();

        public static string Ask(IWin32Window owner, string question, string given)
        {
            using (AskForm f = new AskForm(question, given))
                return f.ShowDialog(owner) == DialogResult.OK ? f.box.Text : null;
        }

        AskForm(string question, string given)
        {
            Text = "Foxhound";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            Label q = Theme.Label(question, Theme.Body, Theme.Text);
            q.Location = new Point(20, 18);
            box.Text = given; box.Font = Theme.Body; box.BackColor = Theme.Panel; box.ForeColor = Theme.Text; box.BorderStyle = BorderStyle.FixedSingle;
            box.Location = new Point(22, 46); box.Width = 336;
            Button ok = Theme.Button("OK", true);
            ok.Location = new Point(196, 84); ok.Width = 76; ok.DialogResult = DialogResult.OK;
            Button cancel = Theme.Button("Cancel", false);
            cancel.Location = new Point(282, 84); cancel.Width = 76; cancel.DialogResult = DialogResult.Cancel;
            Controls.AddRange(new Control[] { q, box, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            ClientSize = new Size(380, 128);
        }
    }

    // The newest release on GitHub. It is only looked at: nothing is downloaded or installed.
    static class Updates
    {
        public const string Repo = "Cosatal/Foxhound";
        public static readonly string Page = "https://github.com/" + Repo + "/releases";

        // Returns the newer tag, or null when this version is the newest; throws when GitHub cannot be asked.
        public static string Newer(out string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            url = Page;
            string json;
            using (WebClient c = new WebClient())
            {
                c.Headers.Add("User-Agent", "Foxhound-launcher");
                c.Headers.Add("Accept", "application/vnd.github+json");
                try { json = c.DownloadString("https://api.github.com/repos/" + Repo + "/releases/latest"); }
                catch (WebException e)
                {
                    HttpWebResponse r = e.Response as HttpWebResponse;
                    if (r != null && r.StatusCode == HttpStatusCode.NotFound) return null;   // no release published yet
                    throw;
                }
            }
            Match tag = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"");
            Match page = Regex.Match(json, "\"html_url\"\\s*:\\s*\"(https://github\\.com/[^\"]+)\"");
            if (!tag.Success) return null;
            if (page.Success) url = page.Groups[1].Value;
            return IsNewer(tag.Groups[1].Value, Application.ProductVersion) ? tag.Groups[1].Value : null;
        }

        public static bool IsNewer(string tag, string mine)
        {
            Match m = Regex.Match(tag, @"\d+(\.\d+){0,3}");
            Version theirs, ours;
            if (!m.Success || !Version.TryParse(m.Value.Contains(".") ? m.Value : m.Value + ".0", out theirs) || !Version.TryParse(mine, out ours)) return false;
            return Norm(theirs) > Norm(ours);
        }

        static Version Norm(Version v) { return new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0)); }

        // Self-check, run with --selftest.
        public static void Test()
        {
            if (!IsNewer("v0.9.0", "0.8.2.0") || IsNewer("v0.8.2", "0.8.2.0") || IsNewer("0.8.1", "0.8.2.0") || !IsNewer("1", "0.8.2.0") || IsNewer("nightly", "0.8.2.0"))
                throw new Exception("Updates.IsNewer");
        }
    }

    class MainForm : ScaledForm
    {
        protected override CreateParams CreateParams
        {
            get { CreateParams p = base.CreateParams; p.ExStyle |= 0x02000000; return p; }   // WS_EX_COMPOSITED
        }

        readonly System.Windows.Forms.Timer motion = new System.Windows.Forms.Timer();
        int markerTarget;
        readonly Store store = Store.Load();
        readonly Card card = Card.Detect();
        readonly string here = Path.GetDirectoryName(Application.ExecutablePath);
        readonly TextBox gameBox, streamlineBox, cacheBox, extraBox, logView;
        readonly Label status, summary, cacheInfo, savesInfo, updateInfo, cacheStage, seriesText, crashText, modInfo, benchInfo;
        readonly Panel seriesBanner, crashBanner;
        readonly SmoothBar cacheBar;
        readonly Button preload, cancelPreload;
        readonly CheckBox retranslate;
        readonly ComboBox presetBox, benchBox;
        readonly ListView runs;
        bool preloading;           // the cache is being built from the Cache page (its bar shows the work)
        int benchMinutes;          // a benchmark run: the game ends this long after its window showed
        DateTime windowShownAt;
        RunInfo lastRun;
        readonly Panel[] pages;
        readonly Button[] nav;
        readonly Panel marker = new Panel();
        readonly OptionsPanel panel;
        readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer();

        LoadingForm loading;
        MenuForm menu;
        Process game;          // the running title
        Process tool;          // a preparing tool
        volatile bool cancelled;
        StreamWriter log;
        string logPath = "";
        IntPtr window = IntPtr.Zero;
        bool quitting;

        string Victory { get { return Path.Combine(here, Settings.Diag(store) ? "victory-diag.exe" : "victory.exe"); } }

        readonly bool playAtOnce;
        bool prepareOnly;
        // The cache was asked for from this window (step 2): back here when it is built, not closed.
        bool cacheFromWindow;

        // Arguments: --game <folder or executable> sets the game folder; --play starts at once
        // with the saved settings (for a shortcut that skips this window); --prepare translates the
        // shaders and compiles the pipelines with the saved settings, then closes without starting
        // the game.
        public MainForm(string[] args)
        {
            for (int n = 0; n < args.Length; n++)
            {
                if (args[n] == "--play") playAtOnce = true;
                else if (args[n] == "--prepare") { playAtOnce = true; prepareOnly = true; }
                else if (args[n] == "--game" && n + 1 < args.Length)
                {
                    string given = args[++n];
                    string exe = File.Exists(given) ? given : Directory.Exists(given) ? Settings.FindExecutable(given) : null;
                    if (exe != null) { store.Set("game_exe", Path.GetFullPath(exe)); store.Save(); }
                }
            }
            Text = "Foxhound";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            const int w = 600, x = 28, side = 184;
            if (!store.Has("resolution") && card.Gb > 0 && card.Gb < 11) store.Set("resolution", "1080");
            if (!store.Has("dlss") && Settings.StreamlineDir(store).Length == 0) FindStreamline();
            Font section = Scaling.Font("Segoe UI Semibold", 10.5f);

            // Play
            Panel playPage = new Panel();
            Label head = Theme.Label("Foxhound", Theme.Head, Theme.Text);
            head.Location = new Point(x, 18);
            Label sub = Theme.Label("Runs your own copy of the title. No game files are included.", Theme.Small, Theme.Dim);
            sub.Location = new Point(x + 2, 56);
            summary = new Label();
            summary.Font = Theme.Body; summary.ForeColor = Theme.Dim; summary.BackColor = Color.Transparent;
            summary.Location = new Point(x, 92); summary.Size = new Size(w, 112);
            Button play = Theme.Button("Play", true);
            play.Font = Scaling.Font("Segoe UI Semibold", 13f);
            play.Location = new Point(x, 210); play.Size = new Size(240, 52);
            play.Click += delegate { Play(); };
            Button modNow = Theme.Button("Mod menu now", false);
            modNow.Location = new Point(x + 252, 222); modNow.Width = 120;
            modNow.Click += delegate { StartModMenu(true); };
            Button keys = Theme.Button("Controls", false);
            keys.Location = new Point(x + 382, 222); keys.Width = 96;
            keys.Click += delegate { using (ControlsForm f = new ControlsForm(false)) f.ShowDialog(this); };
            Button shortcut = Theme.Button("Shortcuts...", false);
            shortcut.Location = new Point(x + 488, 222); shortcut.Width = 112;
            ContextMenuStrip shortcuts = new ContextMenuStrip();
            shortcuts.Items.Add("Desktop shortcut: this launcher", null, delegate { status.Text = MakeShortcut("Foxhound", "", "Foxhound launcher") ? "\"Foxhound\" is on the desktop." : "The shortcut could not be made."; });
            shortcuts.Items.Add("Desktop shortcut: play at once (no window)", null, delegate { status.Text = MakeShortcut("Foxhound - Play", "--play", "Starts the game with the saved settings") ? "\"Foxhound - Play\" is on the desktop." : "The shortcut could not be made."; });
            shortcuts.Items.Add("Desktop shortcut: preload shaders and pipelines", null, delegate { status.Text = MakeShortcut("Foxhound - Preload", "--prepare", "Translates the shaders and compiles the pipelines, then closes") ? "\"Foxhound - Preload\" is on the desktop." : "The shortcut could not be made."; });
            shortcut.Click += delegate { shortcuts.Show(shortcut, new Point(0, shortcut.Height)); };
            // Looks at the card, the monitor, the RAM and the processor, and sets the lists (after asking).
            Button recommend = Theme.Button("Recommended settings", false);
            recommend.Location = new Point(x + w - 176, 22); recommend.Size = new Size(176, 30);
            recommend.Click += delegate
            {
                if (Recommended.Ask(this, store, card, false)) { panel.Fill(); ShowPaths(); status.Text = "The recommended settings are set."; }
            };
            seriesBanner = Banner(x, 280, w, 44, Color.FromArgb(44, 36, 12), out seriesText);
            Button toS = Theme.Button("Use Series S", true);
            toS.Location = new Point(w - 132, 7); toS.Size = new Size(124, 30);
            toS.Click += delegate { store.Set("resolution", "1080"); store.Save(); panel.Fill(); ShowPaths(); status.Text = "The Series S profile is set."; };
            seriesBanner.Controls.Add(toS);
            crashBanner = Banner(x, 334, w, 64, Theme.AccentFill, out crashText);
            Button crashZip = Theme.Button("Crash report", false);
            crashZip.Location = new Point(w - 214, 17); crashZip.Width = 110;
            crashZip.Click += delegate { MakeReport(); };
            Button crashSeen = Theme.Button("Dismiss", false);
            crashSeen.Location = new Point(w - 96, 17); crashSeen.Width = 88;
            crashSeen.Click += delegate { if (lastRun != null) { store.Set("crash_seen", lastRun.File); store.Save(); } crashBanner.Visible = false; };
            crashBanner.Controls.AddRange(new Control[] { crashZip, crashSeen });
            playPage.Controls.AddRange(new Control[] { head, sub, recommend, summary, play, modNow, keys, shortcut, seriesBanner, crashBanner });

            // Settings
            Panel setPage = new Panel();
            Label setHead = Theme.Label("Settings", Theme.Head, Theme.Text);
            setHead.Location = new Point(x, 18);
            Label presetLabel = Theme.Label("Preset", Theme.Body, Theme.Text);
            presetLabel.Location = new Point(x, 75);
            presetBox = new ComboBox();
            presetBox.DropDownStyle = ComboBoxStyle.DropDownList; presetBox.FlatStyle = FlatStyle.Flat;
            presetBox.BackColor = Theme.Panel; presetBox.ForeColor = Theme.Text; presetBox.Font = Theme.Body;
            presetBox.Location = new Point(x + 130, 71); presetBox.Width = 190;
            Button presetLoad = Theme.Button("Load", false);
            presetLoad.Location = new Point(x + 330, 69); presetLoad.Width = 72;
            presetLoad.Click += delegate { LoadPreset(); };
            Button presetSave = Theme.Button("Save as...", false);
            presetSave.Location = new Point(x + 410, 69); presetSave.Width = 96;
            presetSave.Click += delegate { SavePreset(); };
            Button presetDelete = Theme.Button("Delete", false);
            presetDelete.Location = new Point(x + 514, 69); presetDelete.Width = 86;
            presetDelete.Click += delegate { DeletePreset(); };
            int y = 116;
            gameBox = PathRow(setPage, "Game folder", x, y, w, PickGame);
            y += 34;
            streamlineBox = PathRow(setPage, "Streamline folder", x, y, w, PickStreamline);
            y += 34;
            cacheBox = PathRow(setPage, "Cache folder", x, y, w, PickCache);
            y += 42;
            panel = new OptionsPanel(store, card, false, w);
            panel.Location = new Point(x, y);
            y += panel.Height + 4;
            Label extraLabel = Theme.Label("Further switches", Theme.Body, Theme.Text);
            extraLabel.Location = new Point(x, y + 4);
            extraBox = new TextBox();
            extraBox.Multiline = true; extraBox.ScrollBars = ScrollBars.Vertical;
            extraBox.BackColor = Theme.Panel; extraBox.ForeColor = Theme.Text; extraBox.BorderStyle = BorderStyle.FixedSingle;
            extraBox.Font = Scaling.Font("Consolas", 9f);
            extraBox.Location = new Point(x + 130, y); extraBox.Size = new Size(w - 130, 50);
            extraBox.Text = store.Get("extra", "").Replace("\n", "\r\n");
            extraBox.Enter += delegate { panel.Hint.Text = "One NAME=value a line, for example AMBIENT=0.6 (VICTORY_ is put in front). The switches are described in the README and in the code where each is read. They override the lists above."; };
            extraBox.Leave += delegate { store.Set("extra", extraBox.Text.Replace("\r", "")); store.Save(); };
            y += 60;
            setPage.Controls.AddRange(new Control[] { setHead, presetLabel, presetBox, presetLoad, presetSave, presetDelete, panel, extraLabel, extraBox });
            int height = Math.Max(y, 470);

            // Cache & saves
            Panel dataPage = new Panel();
            Label dataHead = Theme.Label("Cache & saves", Theme.Head, Theme.Text);
            dataHead.Location = new Point(x, 18);
            Label cacheHead = Theme.Label("Shaders and pipelines", section, Theme.Text);
            cacheHead.Location = new Point(x, 66);
            cacheInfo = Theme.Label("", Theme.Body, Theme.Dim);
            cacheInfo.AutoSize = false; cacheInfo.Location = new Point(x, 90); cacheInfo.Size = new Size(w, 40);
            preload = Theme.Button("Preload shaders & pipelines", true);
            preload.Location = new Point(x, 132); preload.Size = new Size(220, 34);
            preload.Click += delegate { BuildCacheNow(); };
            cancelPreload = Theme.Button("Cancel", false);
            cancelPreload.Location = new Point(x + 230, 135); cancelPreload.Width = 90;
            cancelPreload.Visible = false;
            cancelPreload.Click += delegate { cancelled = true; EndProcess(tool); cacheStage.Text = "Cancelling..."; };
            Button openCache = Theme.Button("Open folder", false);
            openCache.Location = new Point(x + 360, 135); openCache.Width = 112;
            openCache.Click += delegate { Directory.CreateDirectory(CacheFolder()); Process.Start("explorer.exe", "\"" + CacheFolder() + "\""); };
            Button clearCache = Theme.Button("Clear cache", false);
            clearCache.Location = new Point(x + 488, 135); clearCache.Width = 112;
            clearCache.Click += delegate { ClearCache(); };
            retranslate = new CheckBox();
            retranslate.Text = "Translate every shader again (after a game update, or if the picture is wrong)";
            retranslate.Font = Theme.Small; retranslate.ForeColor = Theme.Dim; retranslate.AutoSize = true;
            retranslate.Location = new Point(x, 172);
            cacheBar = new SmoothBar();
            cacheBar.Location = new Point(x, 200); cacheBar.Size = new Size(w, 8);
            cacheStage = Theme.Label("", Theme.Small, Theme.Dim);
            cacheStage.AutoSize = false; cacheStage.Location = new Point(x, 218); cacheStage.Size = new Size(w, 48);
            Label savesHead = Theme.Label("Saves", section, Theme.Text);
            savesHead.Location = new Point(x, 274);
            savesInfo = Theme.Label("", Theme.Body, Theme.Dim);
            savesInfo.AutoSize = false; savesInfo.Location = new Point(x, 298); savesInfo.Size = new Size(w, 80);
            Button backup = Theme.Button("Back up saves", true);
            backup.Location = new Point(x, 382); backup.Size = new Size(150, 34);
            backup.Click += delegate
            {
                try { SetCustomData(); status.Text = "Saves backed up to " + Saves.Backup(false) + "."; }
                catch (Exception e) { status.Text = "The saves could not be backed up: " + e.Message; }
                RefreshData();
            };
            Button restore = Theme.Button("Restore...", false);
            restore.Location = new Point(x + 162, 385); restore.Width = 120;
            restore.Click += delegate { RestoreSaves(); };
            Button openSaves = Theme.Button("Open backups", false);
            openSaves.Location = new Point(x + 294, 385); openSaves.Width = 120;
            openSaves.Click += delegate { Directory.CreateDirectory(Saves.BackupDir); Process.Start("explorer.exe", "\"" + Saves.BackupDir + "\""); };
            CheckBox autoBackup = new CheckBox();
            autoBackup.Text = "Back up the saves before each launch (the last " + Saves.AutoKept + " are kept)";
            autoBackup.Font = Theme.Body; autoBackup.ForeColor = Theme.Text; autoBackup.AutoSize = true;
            autoBackup.Location = new Point(x, 426);
            autoBackup.Checked = store.Get("auto_backup", "1") == "1";
            autoBackup.CheckedChanged += delegate { store.Set("auto_backup", autoBackup.Checked ? "1" : "0"); store.Save(); };
            dataPage.Controls.AddRange(new Control[] { dataHead, cacheHead, cacheInfo, preload, cancelPreload, openCache, clearCache, retranslate, cacheBar, cacheStage, savesHead, savesInfo, backup, restore, openSaves, autoBackup });

            // History & benchmark
            Panel histPage = new Panel();
            Label histHead = Theme.Label("History & benchmark", Theme.Head, Theme.Text);
            histHead.Location = new Point(x, 18);
            Label benchLabel = Theme.Label("Benchmark", section, Theme.Text);
            benchLabel.Location = new Point(x, 66);
            benchBox = new ComboBox();
            benchBox.DropDownStyle = ComboBoxStyle.DropDownList; benchBox.FlatStyle = FlatStyle.Flat;
            benchBox.BackColor = Theme.Panel; benchBox.ForeColor = Theme.Text; benchBox.Font = Theme.Body;
            benchBox.Items.AddRange(new object[] { "2 minutes", "5 minutes", "10 minutes" });
            benchBox.SelectedIndex = 1;
            benchBox.Location = new Point(x + 100, 64); benchBox.Width = 120;
            Button bench = Theme.Button("Start benchmark", true);
            bench.Location = new Point(x + 232, 60); bench.Size = new Size(160, 34);
            bench.Click += delegate { benchMinutes = new int[] { 2, 5, 10 }[benchBox.SelectedIndex]; Play(); if (loading == null && game == null) benchMinutes = 0; };
            benchInfo = Theme.Label("Starts the game with the current settings, measures the frame rate from 30 s after its window shows, and ends it after the time chosen. Take the same route each time to compare settings.", Theme.Small, Theme.Dim);
            benchInfo.AutoSize = false; benchInfo.Location = new Point(x, 100); benchInfo.Size = new Size(w, 34);
            runs = new ListView();
            runs.View = View.Details; runs.FullRowSelect = true; runs.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            runs.BackColor = Theme.Panel; runs.ForeColor = Theme.Text; runs.BorderStyle = BorderStyle.FixedSingle; runs.Font = Theme.Small;
            runs.Location = new Point(x, 140); runs.Size = new Size(w, height - 190);
            foreach (string[] col in new string[][] { new[] { "Date", "108" }, new[] { "Kind", "62" }, new[] { "Length", "56" }, new[] { "Avg fps", "56" }, new[] { "Low 5%", "54" }, new[] { "Profile", "64" }, new[] { "DLSS", "100" }, new[] { "End", "300" } })
                runs.Columns.Add(col[0], int.Parse(col[1]));
            runs.ItemActivate += delegate { OpenRunLog(); };
            runs.OwnerDraw = true;
            runs.DrawItem += delegate(object o, DrawListViewItemEventArgs e) { e.DrawDefault = true; };
            runs.DrawSubItem += delegate(object o, DrawListViewSubItemEventArgs e) { e.DrawDefault = true; };
            runs.DrawColumnHeader += delegate(object o, DrawListViewColumnHeaderEventArgs e)
            {
                using (SolidBrush back = new SolidBrush(Theme.Track)) e.Graphics.FillRectangle(back, e.Bounds);
                using (Pen line = new Pen(Theme.Border)) e.Graphics.DrawLine(line, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 4);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, Theme.Small, new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height), Theme.Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            };
            Button openRun = Theme.Button("Open its log", false);
            openRun.Location = new Point(x, height - 42); openRun.Width = 120;
            openRun.Click += delegate { OpenRunLog(); };
            histPage.Controls.AddRange(new Control[] { histHead, benchLabel, benchBox, bench, benchInfo, runs, openRun });

            // Mod menu
            Panel modPage = new Panel();
            Label modHead = Theme.Label("Mod menu", Theme.Head, Theme.Text);
            modHead.Location = new Point(x, 18);
            modInfo = Theme.Label("", Theme.Body, Theme.Dim);
            modInfo.AutoSize = false; modInfo.Location = new Point(x, 66); modInfo.Size = new Size(w, 40);
            Button modStart = Theme.Button("Start now", true);
            modStart.Location = new Point(x, 110); modStart.Size = new Size(130, 34);
            modStart.Click += delegate { StartModMenu(true); };
            Button modPick = Theme.Button("Change...", false);
            modPick.Location = new Point(x + 142, 113); modPick.Width = 100;
            modPick.Click += delegate { PickModMenu(); };
            Button modFolder = Theme.Button("Open folder", false);
            modFolder.Location = new Point(x + 254, 113); modFolder.Width = 112;
            modFolder.Click += delegate { string m = ModMenu(); if (m != null) Process.Start("explorer.exe", "/select,\"" + m + "\""); };
            CheckBox withMenu = new CheckBox();
            withMenu.Text = "Start it with the game";
            withMenu.Font = Theme.Body; withMenu.ForeColor = Theme.Text; withMenu.AutoSize = true;
            withMenu.Location = new Point(x, 156);
            withMenu.Checked = store.Get("modmenu", "0") == "1";
            withMenu.CheckedChanged += delegate { store.Set("modmenu", withMenu.Checked ? "1" : "0"); store.Save(); };
            Label modKeys = Theme.Label(
                "It waits for victory.exe, loads cta_payload.dll (keep it beside the exe) into the game and draws over it.\r\n\r\n" +
                "F2: show or hide the menu\r\nUp / Down: choose\r\nEnter / Right: confirm\r\nEsc / Left: back\r\nDigits and -: type a number (Player page)\r\n" +
                "No clip: Z/W S Q/A D to move, Space up, Ctrl down, Shift fast", Theme.Body, Theme.Text);
            modKeys.AutoSize = false; modKeys.Location = new Point(x, 192); modKeys.Size = new Size(w, 170);
            modPage.Controls.AddRange(new Control[] { modHead, modInfo, modStart, modPick, modFolder, withMenu, modKeys });

            // Logs & help
            Panel logPage = new Panel();
            Label logHead = Theme.Label("Logs & help", Theme.Head, Theme.Text);
            logHead.Location = new Point(x, 18);
            Button checks = Theme.Button("System check", true);
            checks.Location = new Point(x, 68); checks.Size = new Size(150, 34);
            checks.Click += delegate { Onboarding(); };
            Button report = Theme.Button("Crash report ZIP", false);
            report.Location = new Point(x + 162, 71); report.Width = 150;
            report.Click += delegate { MakeReport(); };
            Button logs = Theme.Button("Open logs folder", false);
            logs.Location = new Point(x + 324, 71); logs.Width = 150;
            logs.Click += delegate { Directory.CreateDirectory(Store.LogDir); Process.Start("explorer.exe", "\"" + Store.LogDir + "\""); };
            logView = new TextBox();
            logView.Multiline = true; logView.ReadOnly = true; logView.WordWrap = false; logView.ScrollBars = ScrollBars.Both;
            logView.BackColor = Theme.Panel; logView.ForeColor = Theme.Text; logView.BorderStyle = BorderStyle.FixedSingle;
            logView.Font = Scaling.Font("Consolas", 8.5f);
            logView.Location = new Point(x, 116); logView.Size = new Size(w, height - 126);
            logPage.Controls.AddRange(new Control[] { logHead, checks, report, logs, logView });

            // About
            Panel aboutPage = new Panel();
            Label aboutHead = Theme.Label("About", Theme.Head, Theme.Text);
            aboutHead.Location = new Point(x, 18);
            Label about = Theme.Label("Version " + Application.ProductVersion + "\r\nFoxhound runs your own copy of the title through the VIctory layer. Source: github.com/" + Updates.Repo + ".", Theme.Body, Theme.Dim);
            about.AutoSize = false; about.Location = new Point(x, 66); about.Size = new Size(w, 58);
            Button update = Theme.Button("Check for updates", true);
            update.Location = new Point(x, 128); update.Size = new Size(180, 34);
            update.Click += delegate { CheckUpdates(true); };
            Button repo = Theme.Button("Releases on GitHub", false);
            repo.Location = new Point(x + 192, 131); repo.Width = 160;
            repo.Click += delegate { Process.Start(Updates.Page); };
            CheckBox autoUpdate = new CheckBox();
            autoUpdate.Text = "Check for updates when the launcher starts (nothing is downloaded by itself)";
            autoUpdate.Font = Theme.Body; autoUpdate.ForeColor = Theme.Text; autoUpdate.AutoSize = true;
            autoUpdate.Location = new Point(x, 178);
            autoUpdate.Checked = store.Get("update_check", "0") == "1";
            autoUpdate.CheckedChanged += delegate { store.Set("update_check", autoUpdate.Checked ? "1" : "0"); store.Save(); };
            updateInfo = Theme.Label("", Theme.Body, Theme.Dim);
            updateInfo.AutoSize = false; updateInfo.Location = new Point(x, 208); updateInfo.Size = new Size(w, 40);
            Label looks = Theme.Label("Appearance", section, Theme.Text);
            looks.Location = new Point(x, 262);
            Button background = Theme.Button("Background image...", false);
            background.Location = new Point(x, 290); background.Width = 170;
            background.Click += delegate
            {
                using (OpenFileDialog d = new OpenFileDialog())
                {
                    d.Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp";
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    store.Set("background", d.FileName); store.Save();
                }
                ApplyBackground();
            };
            Button noBackground = Theme.Button("No background", false);
            noBackground.Location = new Point(x + 182, 290); noBackground.Width = 140;
            noBackground.Click += delegate { store.Set("background", ""); store.Save(); ApplyBackground(); };
            Label looksHint = Theme.Label("Shown, darkened, behind the Play page. Use a picture of your own.", Theme.Small, Theme.Dim);
            looksHint.Location = new Point(x, 326);
            aboutPage.Controls.AddRange(new Control[] { aboutHead, about, update, repo, autoUpdate, updateInfo, looks, background, noBackground, looksHint });

            // The side bar
            pages = new Panel[] { playPage, setPage, dataPage, histPage, modPage, logPage, aboutPage };
            string[] names = { "Play", "Settings", "Cache & saves", "History", "Mod menu", "Logs & help", "About" };
            Panel bar = new Panel();
            bar.BackColor = Theme.Panel; bar.Location = new Point(0, 4); bar.Size = new Size(side, height + 44);
            Label logo = Theme.Label("FOXHOUND", Scaling.Font("Segoe UI Semibold", 15f), Theme.Accent);
            logo.Location = new Point(20, 20);
            Label tag = Theme.Label("Launcher " + Application.ProductVersion, Theme.Small, Theme.Dim);
            tag.Location = new Point(22, 50);
            bar.Controls.AddRange(new Control[] { logo, tag });
            marker.BackColor = Theme.Accent; marker.Size = new Size(4, 40);
            bar.Controls.Add(marker);
            nav = new Button[names.Length];
            for (int n = 0; n < names.Length; n++)
            {
                int page = n;
                Button b = new Button();
                b.UseMnemonic = false; b.Text = names[n]; b.TextAlign = ContentAlignment.MiddleLeft; b.Padding = new Padding(16, 0, 0, 0);
                b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = 0; b.FlatAppearance.MouseOverBackColor = Theme.AccentFill;
                b.Font = Theme.Body; b.ForeColor = Theme.Text; b.BackColor = Theme.Panel;
                b.Location = new Point(0, 90 + n * 42); b.Size = new Size(side, 40);
                b.Click += delegate { ShowPage(page); };
                nav[n] = b;
                bar.Controls.Add(b);
            }
            Button quit = Theme.Button("Close", false);
            quit.Location = new Point(20, height - 4); quit.Width = side - 40;
            quit.Click += delegate { Close(); };
            bar.Controls.Add(quit);
            foreach (Panel pg in pages)
            {
                pg.BackColor = Theme.Back; pg.Location = new Point(side, 4); pg.Size = new Size(w + 2 * x, height);
            }
            status = new Label();
            status.Font = Theme.Small; status.ForeColor = Theme.AccentSoft; status.BackColor = Theme.Back;
            status.Location = new Point(side + x, height + 8); status.Size = new Size(w, 36);
            recommend.Enter += delegate { status.Text = "Checks this PC (graphics card and its memory, monitor resolution and refresh rate, RAM, processor threads, Windows' GPU scheduling) and proposes the settings for the highest frame rate that keeps the picture. Nothing changes before you agree."; };
            Controls.Add(Theme.Strip(side + w + 2 * x));
            Controls.Add(bar);
            Controls.AddRange(pages);
            Controls.Add(status);
            ClientSize = new Size(side + w + 2 * x, height + 48);
            FillPresets();
            ApplyBackground();
            ShowPage(0);
            marker.Top = markerTarget;
            // Fade in; the menu's marker slides to the page chosen.
            Opacity = 0;
            motion.Interval = 15;
            motion.Tick += delegate
            {
                bool busy = false;
                if (Opacity < 1) { Opacity = Math.Min(1, Opacity + 0.12); busy = true; }
                int dy = markerTarget - marker.Top;
                if (dy != 0) { marker.Top += Math.Abs(dy) <= 2 ? dy : (int)Math.Round(dy * 0.35); busy = true; }
                if (!busy) motion.Stop();
            };
            Shown += delegate { motion.Start(); };
            AcceptButton = play;
            watch.Interval = 40;
            watch.Tick += delegate { Watch(); };
            Shown += delegate { FirstStart(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                store.Set("extra", extraBox.Text.Replace("\r", ""));
                store.Save();
                if (preloading) { cancelled = true; EndProcess(tool); }
                if (game != null && !quitting) { e.Cancel = true; Hide(); }
            };
            ShowPaths();
            panel.Fill();
        }

        TextBox PathRow(Control parent, string label, int x, int y, int w, Action pick)
        {
            Label l = Theme.Label(label, Theme.Body, Theme.Text);
            l.Location = new Point(x, y + 5);
            TextBox t = new TextBox();
            t.ReadOnly = true; t.BackColor = Theme.Panel; t.ForeColor = Theme.Text; t.BorderStyle = BorderStyle.FixedSingle;
            t.Font = Theme.Body;
            t.Location = new Point(x + 130, y + 1); t.Width = w - 130 - 96;
            Button b = Theme.Button("Change...", false);
            b.Location = new Point(x + w - 88, y - 1); b.Size = new Size(88, 28);
            b.Click += delegate { pick(); };
            parent.Controls.AddRange(new Control[] { l, t, b });
            return t;
        }

        void ShowPaths()
        {
            string exe = store.Get("game_exe", "");
            gameBox.Text = exe.Length > 0 ? Path.GetDirectoryName(exe) : "(not set)";
            string sl = Settings.StreamlineDir(store);
            streamlineBox.Text = sl.Length > 0 ? sl : "(not set: no DLSS)";
            string cache = Settings.CacheDir(store);
            cacheBox.Text = cache.Length > 0 ? cache : "(default: " + Settings.DefaultCacheDir + ")";
            summary.Text = "Game: " + (exe.Length > 0 ? Path.GetDirectoryName(exe) : "not set (Settings)") +
                "\r\nCard: " + (card.Name.Length > 0 ? card.Name : "not found") + (card.Gb > 0 ? string.Format(" ({0:0} GB)", card.Gb) : "") +
                "\r\nProfile: " + (Settings.SeriesS(store) ? "Series S (1080p class)" : "Series X (" + store.Get("resolution", "1440") + ")") +
                "\r\nDLSS: " + (sl.Length > 0 ? store.Get("dlss", "off") : "no Streamline folder") +
                "\r\nMod menu: " + (ModMenu() == null ? "ClaudeTheftAuto.exe not found" : store.Get("modmenu", "0") == "1" ? "starts with the game" : "found (Mod menu page)") +
                "\r\nSaves backed up before each launch: " + (store.Get("auto_backup", "1") == "1" ? "yes" : "no");
        }

        Panel Banner(int x, int y, int w, int h, Color back, out Label text)
        {
            Panel b = new Panel();
            b.BackColor = back; b.Location = new Point(x, y); b.Size = new Size(w, h); b.Visible = false;
            text = Theme.Label("", Theme.Small, Theme.Text);
            text.AutoSize = false; text.Location = new Point(10, 6); text.Size = new Size(w - 230, h - 10);
            b.Controls.Add(text);
            return b;
        }

        void ShowBanners()
        {
            seriesBanner.Visible = card.Gb > 0 && card.Gb < 11.5 && !Settings.SeriesS(store);
            seriesText.Text = string.Format("Your card has {0:0} GB. Under 12 GB the Series S profile is advised: the Series X profile can run out of the card's memory.", card.Gb);
            seriesText.Width = seriesBanner.Width - 150;
            if (game != null) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<RunInfo> all;
                try { all = History.Update(game != null ? logPath : null); } catch (Exception) { return; }
                Ui(delegate
                {
                    lastRun = all.Count > 0 ? all[0] : null;
                    bool show = lastRun != null && lastRun.Level > 0 && store.Get("crash_seen", "") != lastRun.File;
                    crashBanner.Visible = show;
                    if (show)
                    {
                        crashBanner.BackColor = lastRun.Level == 2 ? Theme.AccentFill : Color.FromArgb(44, 36, 12);
                        crashText.Text = "Last run (" + lastRun.Start.ToString("g", CultureInfo.CurrentCulture) + "): " + lastRun.End + "\r\n" + lastRun.Advice;
                    }
                    FillRuns(all);
                });
            });
        }

        void FillRuns(List<RunInfo> all)
        {
            runs.BeginUpdate();
            runs.Items.Clear();
            foreach (RunInfo r in all)
            {
                ListViewItem item = new ListViewItem(new string[] {
                    r.Start.ToString("g", CultureInfo.CurrentCulture), r.Bench > 0 ? "Bench " + r.Bench + " min" : "Play",
                    string.Format("{0:0} min", r.Minutes), r.Fps > 0 ? r.Fps.ToString("0.0") : "-", r.Low > 0 ? r.Low.ToString("0.0") : "-",
                    r.Console, r.Dlss, r.End });
                item.Tag = r.File;
                item.ForeColor = r.Level == 2 ? Theme.Bad : r.Level == 1 ? Theme.Warn : Theme.Text;
                runs.Items.Add(item);
            }
            runs.EndUpdate();
        }

        void OpenRunLog()
        {
            if (runs.SelectedItems.Count == 0) { status.Text = "Choose a run in the list."; return; }
            string log = Path.Combine(Store.LogDir, (string)runs.SelectedItems[0].Tag);
            if (File.Exists(log)) Process.Start("notepad.exe", "\"" + log + "\"");
            else status.Text = "That log is gone (the last 8 are kept).";
        }

        // After a run: its line in the history, and a benchmark's result.
        void AfterRun(string log, int bench)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<RunInfo> all;
                try { all = History.Update(null); } catch (Exception) { return; }
                RunInfo done = all.Find(delegate(RunInfo r) { return string.Equals(r.File, Path.GetFileName(log), StringComparison.OrdinalIgnoreCase); });
                Ui(delegate
                {
                    FillRuns(all);
                    ShowBanners();
                    if (bench == 0 || done == null) return;
                    string text = done.Fps > 0
                        ? string.Format("Benchmark, {0} min, {1}, DLSS {2}:\r\naverage {3:0.0} fps, low (5%) {4:0.0} fps.", bench, done.Console, done.Dlss, done.Fps, done.Low)
                        : "The benchmark got no frame rate (the game ended too soon?).";
                    benchInfo.Text = text.Replace("\r\n", " ");
                    status.Text = text.Replace("\r\n", " ");
                    ShowPage(3);
                    MessageBox.Show(this, text, "Foxhound", MessageBoxButtons.OK, MessageBoxIcon.Information);
                });
            });
        }

        void MakeReport()
        {
            try { string zip = Report.Make(Prechecks.Run(store, card, here)); status.Text = "On the desktop: " + Path.GetFileName(zip) + ". Look inside before sharing it."; }
            catch (Exception e) { status.Text = "The report could not be made: " + e.Message; }
        }

        void SetCustomData()
        {
            string d;
            Saves.Custom = Settings.Environment_(store, card).TryGetValue("VICTORY_DATA_DIR", out d) ? d : "";
        }

        void FillPresets()
        {
            presetBox.Items.Clear();
            presetBox.Items.AddRange(Presets.Names());
            if (presetBox.Items.Count > 0) presetBox.SelectedIndex = 0;
        }

        void LoadPreset()
        {
            if (presetBox.SelectedItem == null) { status.Text = "No preset yet: Save as... keeps the current settings under a name."; return; }
            string name = (string)presetBox.SelectedItem;
            try
            {
                Presets.Load(name, store, card);
                panel.Fill();
                extraBox.Text = store.Get("extra", "").Replace("\n", "\r\n");
                ShowPaths();
                status.Text = "Preset \"" + name + "\" loaded.";
            }
            catch (Exception e) { status.Text = "The preset could not be read: " + e.Message; }
        }

        void SavePreset()
        {
            store.Set("extra", extraBox.Text.Replace("\r", ""));
            string name = AskForm.Ask(this, "Name of this preset:", presetBox.SelectedItem as string ?? "");
            if (name == null) return;
            name = Presets.Clean(name);
            if (name.Length == 0) { status.Text = "The name is empty."; return; }
            try { Presets.Save(name, store, card); FillPresets(); presetBox.SelectedItem = name; status.Text = "Preset \"" + name + "\" saved."; }
            catch (Exception e) { status.Text = "The preset could not be saved: " + e.Message; }
        }

        void DeletePreset()
        {
            if (presetBox.SelectedItem == null) return;
            string name = (string)presetBox.SelectedItem;
            if (MessageBox.Show(this, "Delete the preset \"" + name + "\"?", "Foxhound", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try { Presets.Delete(name); } catch (Exception e) { status.Text = "The preset could not be deleted: " + e.Message; }
            FillPresets();
        }

        void ApplyBackground()
        {
            Panel page = pages[0];
            Image old = page.BackgroundImage;
            page.BackgroundImage = null;
            if (old != null) old.Dispose();
            string file = store.Get("background", "");
            if (file.Length == 0 || !File.Exists(file)) return;
            try
            {
                Bitmap cover = new Bitmap(page.Width, page.Height);
                using (FileStream fs = File.OpenRead(file))
                using (Image img = Image.FromStream(fs))
                using (Graphics g = Graphics.FromImage(cover))
                {
                    float scale = Math.Max((float)page.Width / img.Width, (float)page.Height / img.Height);
                    float iw = img.Width * scale, ih = img.Height * scale;
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(img, (page.Width - iw) / 2, (page.Height - ih) / 2, iw, ih);
                    using (SolidBrush dark = new SolidBrush(Color.FromArgb(185, Theme.Back))) g.FillRectangle(dark, 0, 0, page.Width, page.Height);
                }
                page.BackgroundImage = cover;
            }
            catch (Exception e) { status.Text = "The picture could not be read: " + e.Message; }
        }

        void PickModMenu()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Filter = "ClaudeTheftAuto.exe|ClaudeTheftAuto.exe";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                store.Set("modmenu_exe", d.FileName); store.Save();
            }
            ShowPage(4);
        }

        void ShowPage(int n)
        {
            SuspendLayout();
            pages[n].Visible = true;
            pages[n].BringToFront();
            for (int k = 0; k < pages.Length; k++)
            {
                if (k != n) pages[k].Visible = false;
                nav[k].BackColor = k == n ? Theme.AccentFill : Theme.Panel;
                nav[k].ForeColor = k == n ? Theme.Text : Theme.Dim;
            }
            ResumeLayout();
            markerTarget = nav[n].Top;
            marker.BringToFront();
            motion.Start();
            if (n == 0) { ShowPaths(); ShowBanners(); }
            if (n == 2) RefreshData();
            if (n == 3) ShowBanners();
            if (n == 4)
            {
                string m = ModMenu();
                modInfo.Text = m != null ? m + (File.Exists(Path.Combine(Path.GetDirectoryName(m), "cta_payload.dll")) ? "" : "\r\ncta_payload.dll is not beside it: the menu cannot load.")
                    : "ClaudeTheftAuto.exe was not found: Change... to choose it.";
            }
            if (n == 5) RefreshLog();
        }

        string CacheFolder()
        {
            string c = Settings.CacheDir(store);
            return c.Length > 0 ? c : Settings.DefaultCacheDir;
        }

        void RefreshData()
        {
            string cache = CacheFolder();
            cacheInfo.Text = cache + "\r\nMeasuring...";
            SetCustomData();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string saves;
                try { saves = Saves.Describe(); } catch (Exception e) { saves = "The saves could not be read: " + e.Message; }
                Ui(delegate { savesInfo.Text = saves; });
                long bytes = 0;
                bool there = Directory.Exists(cache);
                if (there)
                    try { foreach (FileInfo f in new DirectoryInfo(cache).EnumerateFiles("*", SearchOption.AllDirectories)) bytes += f.Length; }
                    catch (Exception) { }
                Ui(delegate { cacheInfo.Text = cache + "\r\n" + (there ? string.Format("{0:0.00} GB. Kept between runs; a driver update, a new version or other settings add to it.", bytes / 1073741824.0) : "Empty: not built yet."); });
            });
        }

        void RefreshLog()
        {
            string newest = null;
            if (Directory.Exists(Store.LogDir))
                foreach (string f in Directory.GetFiles(Store.LogDir, "*.log"))
                    if (newest == null || File.GetLastWriteTimeUtc(f) > File.GetLastWriteTimeUtc(newest)) newest = f;
            if (newest == null) { logView.Text = "No log yet: one is written each time the game runs."; return; }
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text;
                try
                {
                    // Only the end of the log (a run's can be tens of MB).
                    using (FileStream f = new FileStream(newest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (f.Length > 120000) f.Seek(-120000, SeekOrigin.End);
                        using (StreamReader rd = new StreamReader(f)) text = rd.ReadToEnd();
                    }
                    int cut = text.IndexOf('\n');
                    if (cut >= 0 && text.Length >= 120000) text = text.Substring(cut + 1);
                    text = Path.GetFileName(newest) + "\r\n\r\n" + text.Replace("\r\n", "\n").Replace("\n", "\r\n");
                }
                catch (Exception e) { text = "The log could not be read: " + e.Message; }
                Ui(delegate { logView.Text = text; logView.SelectionStart = logView.TextLength; logView.ScrollToCaret(); });
            });
        }

        void ClearCache()
        {
            if (game != null || loading != null) { status.Text = "Close the game first."; return; }
            string cache = CacheFolder();
            if (MessageBox.Show(this, "Delete the cache in\n" + cache + "?\n\nThis cannot be undone. Rebuilding it takes a long while (Build cache, or the next Play).",
                "Foxhound", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try
            {
                if (Directory.Exists(cache)) Directory.Delete(cache, true);
                File.Delete(Path.Combine(Store.Dir, "prepared.txt"));
                status.Text = "The cache is cleared.";
            }
            catch (Exception e) { status.Text = "The cache could not be cleared fully: " + e.Message; }
            RefreshData();
        }

        void RestoreSaves()
        {
            if (game != null) { status.Text = "Close the game first."; return; }
            string zip;
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Filter = "Saves backup (*.zip)|*.zip";
                d.InitialDirectory = Saves.BackupDir;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                zip = d.FileName;
            }
            if (MessageBox.Show(this, "Put back the saves of\n" + Path.GetFileName(zip) + "?\n\nThe saves there now are backed up first, then replaced.",
                "Foxhound", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try
            {
                string before = null;
                SetCustomData();
                try { before = Saves.Backup(false); } catch (IOException) { }
                int n = Saves.Restore(zip);
                status.Text = n + " files put back." + (before != null ? " The saves before are in " + Path.GetFileName(before) + "." : "");
            }
            catch (Exception e) { status.Text = "The saves could not be put back: " + e.Message; }
            RefreshData();
        }

        // ClaudeTheftAuto.exe: the one chosen before, else beside this launcher or in a ClaudeTheftAuto folder up the tree.
        string ModMenu()
        {
            string saved = store.Get("modmenu_exe", "");
            if (saved.Length > 0 && File.Exists(saved)) return saved;
            for (string d = here; d != null; d = Path.GetDirectoryName(d))
                foreach (string c in new[] { Path.Combine(d, "ClaudeTheftAuto.exe"), Path.Combine(d, "ClaudeTheftAuto", "ClaudeTheftAuto.exe") })
                    if (File.Exists(c)) return c;
            return null;
        }

        // The mod menu waits for victory.exe by itself, so it can start before the game or with it.
        void StartModMenu(bool ask)
        {
            string exe = ModMenu();
            if (exe == null && ask) { PickModMenu(); exe = ModMenu(); }
            if (exe == null) { Ui(delegate { status.Text = "ClaudeTheftAuto.exe was not found."; }); return; }
            if (Process.GetProcessesByName("ClaudeTheftAuto").Length > 0) { Ui(delegate { status.Text = "The mod menu is running already (F2 in the game)."; }); return; }
            try
            {
                ProcessStartInfo i = new ProcessStartInfo(exe);
                i.WorkingDirectory = Path.GetDirectoryName(exe);
                i.UseShellExecute = true;
                Process.Start(i);
                Ui(delegate { status.Text = "Mod menu started: it attaches when the game runs (F2 shows it)."; });
            }
            catch (Exception e) { Ui(delegate { status.Text = "The mod menu could not be started: " + e.Message; }); }
        }

        void CheckUpdates(bool asked)
        {
            if (asked) updateInfo.Text = "Asking GitHub...";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text, url = Updates.Page, tag = null;
                try
                {
                    tag = Updates.Newer(out url);
                    text = tag != null ? "Version " + tag + " is out. Its page opens in your browser: download it there." : "This is the newest version.";
                }
                catch (Exception e) { text = "GitHub could not be asked: " + e.Message; }
                Ui(delegate
                {
                    updateInfo.Text = text;
                    if (tag == null) return;
                    status.Text = "Update: " + tag + " is out (About).";
                    if (MessageBox.Show(this, "Foxhound " + tag + " is out (this is " + Application.ProductVersion + ").\n\nOpen its page on GitHub?", "Foxhound",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                        Process.Start(url);
                });
            });
        }

        void FirstStart()
        {
            if (!File.Exists(Victory))
            {
                status.Text = "victory.exe is not beside this launcher. Keep the files of the release together.";
                return;
            }
            string exe = store.Get("game_exe", "");
            if (exe.Length == 0 || !File.Exists(exe))
            {
                MessageBox.Show(this, "Welcome.\n\nChoose the folder that holds your own copy of the title (the folder with its .exe). It is asked once.", "Foxhound", MessageBoxButtons.OK, MessageBoxIcon.Information);
                PickGame();
            }
            if (store.Get("shortcut_made", "0") != "1" && File.Exists(store.Get("game_exe", "")))
            {
                if (MakeShortcut("Foxhound", "", "Foxhound launcher")) status.Text = "A shortcut to this launcher was put on the desktop.";
                store.Set("shortcut_made", "1");
                store.Save();
            }
            // Once, at the first start that has a game folder: this PC is looked at and settings are proposed
            // (not when a shortcut starts the game at once).
            if (!playAtOnce && store.Get("recommended_asked", "0") != "1" && File.Exists(store.Get("game_exe", "")))
            {
                store.Set("recommended_asked", "1");
                store.Save();
                if (Recommended.Ask(this, store, card, true)) { panel.Fill(); status.Text = "The recommended settings are set."; }
            }
            if (!playAtOnce && store.Get("onboarded", "0") != "1" && File.Exists(store.Get("game_exe", "")))
            {
                store.Set("onboarded", "1");
                store.Save();
                Onboarding();
            }
            if (!playAtOnce && store.Get("update_check", "0") == "1") CheckUpdates(false);
            if (playAtOnce && File.Exists(store.Get("game_exe", ""))) Play();
        }

        // Step 1 the prechecks, step 2 the cache (built with the settings of this window).
        void Onboarding()
        {
            bool build;
            using (OnboardingForm f = new OnboardingForm(Prechecks.Run(store, card, here))) { f.ShowDialog(this); build = f.BuildCache; }
            if (build) BuildCacheNow();
        }

        void BuildCacheNow()
        {
            if (game != null || loading != null || preloading) { status.Text = "The game or a preload is running."; return; }
            ShowPage(2);
            if (retranslate.Checked)
            {
                try { File.Delete(Path.Combine(Store.Dir, "prepared.txt")); } catch (IOException) { }
                retranslate.Checked = false;
            }
            prepareOnly = true;
            cacheFromWindow = true;
            Play();
            if (!preloading) { prepareOnly = false; cacheFromWindow = false; }
        }

        void PickGame()
        {
            while (true)
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = "The folder that holds your own copy of the title (the folder with its .exe).";
                    d.ShowNewFolderButton = false;
                    string now = store.Get("game_exe", "");
                    if (now.Length > 0) d.SelectedPath = Path.GetDirectoryName(now);
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    string exe = Settings.FindExecutable(d.SelectedPath);
                    if (exe != null)
                    {
                        store.Set("game_exe", exe);
                        store.Save();
                        ShowPaths();
                        status.Text = "";
                        return;
                    }
                    if (MessageBox.Show(this, "The title's executable was not found in\n" + d.SelectedPath + "\n(nor one folder below). Choose another folder?", "Foxhound", MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) != DialogResult.Retry) return;
                }
            }
        }

        // The folder of sl.interposer.dll: the folder given, or below it (an SDK's bin\x64).
        static string InterposerFolder(string folder, int depth)
        {
            try
            {
                if (File.Exists(Path.Combine(folder, "sl.interposer.dll"))) return folder;
                if (depth == 0) return null;
                foreach (string sub in Directory.GetDirectories(folder))
                {
                    string name = Path.GetFileName(sub).ToLowerInvariant();
                    if (name == "development" || name == "arm64" || name == "x86") continue;   // unsigned or other builds
                    string found = InterposerFolder(sub, depth - 1);
                    if (found != null) return found;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        void FindStreamline()
        {
            foreach (string guess in new string[] { Environment.GetEnvironmentVariable("VICTORY_STREAMLINE_DIR"), Path.Combine(here, "streamline") })
            {
                if (string.IsNullOrEmpty(guess) || !Directory.Exists(guess)) continue;
                string found = InterposerFolder(guess, 3);
                if (found != null) { store.Set("streamline_dir", found); return; }
            }
            if (!store.Has("dlss")) store.Set("dlss", "off");
        }

        // The folder of the translated shaders and pipelines (several GB): another drive when C: is full.
        void PickCache()
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.Description = "A folder for Foxhound's caches (translated shaders, pipelines: several GB). They are made again there on the next start (once). The old folder (" + Settings.DefaultCacheDir + " unless changed before) can then be deleted by hand. Choose the default folder to go back.";
                d.ShowNewFolderButton = true;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string chosen = Path.GetFullPath(d.SelectedPath);
                bool isDefault = string.Equals(chosen.TrimEnd(Path.DirectorySeparatorChar), Settings.DefaultCacheDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
                store.Set("cache_dir", isDefault ? "" : chosen);
                store.Save();
                ShowPaths();
            }
        }

        void PickStreamline()
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.Description = "The folder of NVIDIA's Streamline SDK (the one you downloaded from NVIDIA and unpacked; its bin\\x64 holds sl.interposer.dll).";
                d.ShowNewFolderButton = false;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string found = InterposerFolder(d.SelectedPath, 3);
                if (found == null)
                {
                    MessageBox.Show(this, "No sl.interposer.dll in that folder or below it.", "Foxhound", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                store.Set("streamline_dir", found);
                if (store.Get("dlss", "off") == "off") store.Set("dlss", "balanced");
                store.Save();
                ShowPaths();
                panel.Fill();
            }
        }

        bool MakeShortcut(string name, string arguments, string description)
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), name + ".lnk");
                IShellLinkW link = (IShellLinkW)new ShellLinkObject();
                link.SetPath(Application.ExecutablePath);
                link.SetArguments(arguments);
                link.SetWorkingDirectory(here);
                link.SetDescription(description);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(path, false);
                return true;
            }
            catch (Exception) { return false; }
        }

        // ---- preparing and starting ----

        void Play()
        {
            if (game != null || loading != null || preloading) return;
            store.Set("extra", extraBox.Text.Replace("\r", ""));
            store.Save();
            if (!File.Exists(Victory)) { status.Text = "victory.exe is not beside this launcher."; return; }
            string exe = store.Get("game_exe", "");
            if (exe.Length == 0 || !File.Exists(exe)) { PickGame(); exe = store.Get("game_exe", ""); if (exe.Length == 0 || !File.Exists(exe)) return; }
            string memory = MemoryCheck.Warning();
            if (memory != null && MessageBox.Show(this, memory, "Foxhound", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            bool fetchD3d12 = D3d12Check.Missing(here);
            if (fetchD3d12 && MessageBox.Show(this, D3d12Check.Question, "Foxhound", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                status.Text = "On Windows 10 the game needs Microsoft's Direct3D 12 runtime beside victory.exe.";
                return;
            }
            Dictionary<string, string> env = Settings.Environment_(store, card);
            string slDir;
            if (env.TryGetValue("VICTORY_STREAMLINE_DIR", out slDir))
            {
                List<string> gone = StreamlineFiles.Missing(slDir, env.ContainsKey("VICTORY_FRAMEGEN"));
                if (gone.Count > 0 && MessageBox.Show(this, "DLSS is on, but these Streamline files are missing in\n" + slDir + ":\n\n" + string.Join("\n", gone.ToArray()) +
                    "\n\nStart anyway?", "Foxhound", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            }
            env["VICTORY_GAME_DIR"] = Path.GetDirectoryName(exe);
            string console = Settings.SeriesS(store) ? "series-s" : "series-x";
            cancelled = false;
            if (!prepareOnly && store.Get("auto_backup", "1") == "1")
            {
                try { SetCustomData(); Saves.Backup(true); }
                catch (Exception) { }   // no saves yet, or a file in use: the run goes on
            }
            if (cacheFromWindow)
            {
                preloading = true;
                preload.Enabled = false;
                cancelPreload.Visible = true;
                cacheBar.Style = ProgressBarStyle.Marquee;
                cacheStage.Text = "Starting...";
                Thread pre = new Thread(delegate() { Prepare(exe, console, env, fetchD3d12); });
                pre.IsBackground = true;
                pre.Start();
                return;
            }
            loading = new LoadingForm();
            loading.Skipped += delegate { EndProcess(tool); };
            loading.Cancelled += delegate { cancelled = true; EndProcess(tool); EndProcess(game); };
            loading.Show();
            Hide();
            Thread t = new Thread(delegate() { Prepare(exe, console, env, fetchD3d12); });
            t.IsBackground = true;
            t.Start();
        }

        void Ui(Action a)
        {
            try { if (IsHandleCreated) BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        void Stage(string stage, string detail, int done, int total)
        {
            Ui(delegate
            {
                if (loading != null) loading.Show_(stage, detail, done, total);
                if (!preloading) return;
                cacheStage.Text = stage + "\r\n" + detail;
                if (total > 0 && done >= 0)
                {
                    cacheBar.Style = ProgressBarStyle.Continuous;
                    cacheBar.Maximum = total; cacheBar.Value = Math.Min(done, total);
                }
                else cacheBar.Style = ProgressBarStyle.Marquee;
            });
        }

        // (Worker thread.) Shaders, pipelines, then the title.
        void Prepare(string exe, string console, Dictionary<string, string> env, bool fetchD3d12)
        {
            try
            {
                Directory.CreateDirectory(Store.LogDir);
                if (fetchD3d12)
                {
                    Stage("Fetching Microsoft's Direct3D 12 runtime", "Windows 10 needs it: about 20 MB from nuget.org, once.", -1, 0);
                    int got = RunTool("get-d3d12", env, Path.Combine(Store.LogDir, "get-d3d12.log"), delegate(string line) { });
                    if (cancelled) { Ui(delegate { BackToLauncher("Cancelled."); }); return; }
                    if (got != 0 || D3d12Check.Missing(here)) { Ui(delegate { BackToLauncher("Microsoft's Direct3D 12 runtime could not be fetched (see get-d3d12.log under Logs)."); }); return; }
                }
                Dictionary<string, string> toolEnv = new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase);
                // The tools cannot ask the card as a run does: NVIDIA and Intel cards run waves of
                // 32 lanes, AMD cards the console's 64.
                if (!card.Amd) toolEnv["VICTORY_HOST_WAVE"] = "32";
                FileInfo layer = new FileInfo(Victory);
                List<string> parts = new List<string>();
                foreach (KeyValuePair<string, string> p in toolEnv)
                    if (Array.IndexOf(Settings.NotOfShaders, p.Key.ToUpperInvariant()) < 0) parts.Add(p.Key + "=" + p.Value);
                parts.Sort(StringComparer.Ordinal);
                string stamp = layer.Length + " " + layer.LastWriteTimeUtc.Ticks + " " + Path.GetDirectoryName(exe) + " " + string.Join(" ", parts.ToArray());
                string stampFile = Path.Combine(Store.Dir, "prepared.txt");
                string before = File.Exists(stampFile) ? File.ReadAllText(stampFile) : "";
                string prepLog = Path.Combine(Store.LogDir, "prepare.log");
                File.WriteAllText(prepLog, "");
                DateTime began = DateTime.Now;
                if (before != stamp)
                {
                    int total = 0;
                    int.TryParse(store.Get("shader_total", "0"), out total);
                    // The title 1.0.2.1 has 25,758 (before a first pass has counted them here).
                    if (total == 0) total = 25758;
                    int last = 0;
                    Stage("Translating the title's shaders", "Once per version of Foxhound and set of switches: a few minutes.", -1, 0);
                    int code = RunTool("shaders \"" + Path.GetDirectoryName(exe) + "\"", toolEnv, prepLog, delegate(string line)
                    {
                        Match m = Regex.Match(line, @"^(\d+) shaders in the cache");
                        if (!m.Success) return;
                        last = int.Parse(m.Groups[1].Value);
                        Stage("Translating the title's shaders", string.Format("{0:N0} shaders done, {1:0} s. Once per version of Foxhound and set of switches.", last, (DateTime.Now - began).TotalSeconds), last, total);
                    });
                    if (cancelled) { Ui(delegate { BackToLauncher("Cancelled."); }); return; }
                    if (code != 0) { Ui(delegate { BackToLauncher("The shaders could not be translated (see prepare.log under Logs). Is the game folder right?"); }); return; }
                    File.WriteAllText(stampFile, stamp);
                    if (last > 0) { int t = last; Ui(delegate { store.Set("shader_total", t.ToString()); store.Save(); }); }
                }
                began = DateTime.Now;
                Stage("Compiling pipelines", "Those earlier runs asked for. Seconds; much longer after an update of Foxhound or of the graphics driver.", -1, 0);
                int known = -1;
                Ui(delegate { if (loading != null) loading.CanSkip(true); });
                RunTool("warm", toolEnv, prepLog, delegate(string line)
                {
                    Match k = Regex.Match(line, @"^(\d+) pipelines known");
                    if (k.Success) known = int.Parse(k.Groups[1].Value);
                    Match m = Regex.Match(line, @"^(\d+) of (\d+), ");
                    if (!m.Success) return;
                    int done = int.Parse(m.Groups[1].Value), all = int.Parse(m.Groups[2].Value);
                    double spent = (DateTime.Now - began).TotalSeconds;
                    double left = done > 0 ? spent * (all - done) / done : 0;
                    string rest = left >= 90 ? string.Format("about {0:0} minutes left", left / 60) : string.Format("about {0:0} s left", left);
                    string slow = left >= 600 ? " The graphics driver is compiling them anew (after an update, or the first time from this folder). Skip starts the game now; they are then compiled as scenes need them, with a slow picture at first." : "";
                    Stage("Compiling pipelines", string.Format("{0:N0} of {1:N0}, {2}.", done, all, rest) + slow, done, all);
                });
                Ui(delegate { if (loading != null) loading.CanSkip(false); });
                if (cancelled) { Ui(delegate { BackToLauncher("Cancelled."); }); return; }
                if (cacheFromWindow)
                {
                    Ui(delegate { prepareOnly = false; cacheFromWindow = false; BackToLauncher("The cache is built: shaders and pipelines are ready."); });
                    return;
                }
                if (prepareOnly)
                {
                    Ui(delegate { if (loading != null) { loading.Close(); loading = null; } Application.Exit(); });
                    return;
                }
                Stage("Starting the title", known == 0
                    ? "First run on this PC: every scene compiles its pipelines the first time it is shown. The first scene keeps the loading picture while they are made (up to two minutes); later ones can be slow and miss objects for about a minute. This is remembered; the next start compiles them here, ahead. F1 while playing: settings."
                    : "The window appears in about half a minute. F1 while playing: settings, restart, quit.", -1, 0);
                Ui(delegate { Start(exe, console, env); });
            }
            catch (Exception e)
            {
                string text = e.Message;
                Ui(delegate { BackToLauncher("Could not prepare: " + text); });
            }
        }

        static ProcessStartInfo Info(string exe, string arguments, string folder, Dictionary<string, string> env)
        {
            ProcessStartInfo i = new ProcessStartInfo(exe, arguments);
            i.UseShellExecute = false; i.CreateNoWindow = true;
            i.RedirectStandardOutput = true; i.RedirectStandardError = true;
            i.StandardOutputEncoding = Encoding.UTF8; i.StandardErrorEncoding = Encoding.UTF8;
            i.WorkingDirectory = folder;
            // Switches left over in this session do not reach the run.
            List<string> old = new List<string>();
            foreach (System.Collections.DictionaryEntry e in i.EnvironmentVariables)
                if (e.Key.ToString().StartsWith("VICTORY_", StringComparison.OrdinalIgnoreCase)) old.Add(e.Key.ToString());
            foreach (string k in old) i.EnvironmentVariables.Remove(k);
            foreach (KeyValuePair<string, string> p in env) i.EnvironmentVariables[p.Key] = p.Value;
            return i;
        }

        int RunTool(string arguments, Dictionary<string, string> env, string logFile, Action<string> line)
        {
            object gate = new object();
            using (StreamWriter w = new StreamWriter(logFile, true, new UTF8Encoding(false)))
            using (Process p = new Process())
            {
                w.AutoFlush = true;
                p.StartInfo = Info(Victory, arguments, here, env);
                DataReceivedEventHandler on = delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (gate) { w.WriteLine(e.Data); }
                    line(e.Data);
                };
                p.OutputDataReceived += on;
                p.ErrorDataReceived += on;
                lock (gate) { w.WriteLine("> victory.exe " + arguments); }
                p.Start();
                tool = p;
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                p.WaitForExit();
                tool = null;
                return p.ExitCode;
            }
        }

        // Ends a tool or the game. The processes `victory warm` starts end by themselves at their
        // next line once the one that started them is gone.
        static void EndProcess(Process p)
        {
            if (p == null) return;
            try
            {
                if (p.HasExited) return;
                p.Kill();
                p.WaitForExit(5000);
            }
            catch (Exception) { }
        }

        void Start(string exe, string console, Dictionary<string, string> env)
        {
            if (cancelled) { BackToLauncher("Cancelled."); return; }
            try
            {
                // The last 8 logs are kept.
                string[] old = Directory.GetFiles(Store.LogDir, "foxhound-*.log");
                Array.Sort(old, StringComparer.Ordinal);
                for (int n = 0; n < old.Length - 7; n++) { try { File.Delete(old[n]); } catch (IOException) { } }
                // A capture trigger left by an earlier run (the layer watches the file and does not remove it) would
                // capture this run's first frame, and a run takes one capture: F2 then did nothing (2026-11-29).
                try { File.Delete(Path.Combine(Settings.CaptureDir, "go")); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                logPath = Path.Combine(Store.LogDir, "foxhound-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                log = new StreamWriter(logPath, false, new UTF8Encoding(false));
                log.AutoFlush = true;
                List<string> parts = new List<string>();
                foreach (KeyValuePair<string, string> p in env) if (p.Key != "VICTORY_GAME_DIR") parts.Add(p.Key + "=" + p.Value);
                parts.Sort(StringComparer.Ordinal);
                log.WriteLine("# launcher " + Application.ProductVersion + "; card: " + card.Name + string.Format(" {0:0.#} GB", card.Gb) + "; console=" + console + "; display=" + store.Get("display", "fullscreen") + "; switches: " + string.Join(" ", parts.ToArray()) + (benchMinutes > 0 ? "; bench=" + benchMinutes : ""));
                Process p2 = new Process();
                p2.StartInfo = Info(Victory, "run \"" + exe + "\" --console " + console + " --execute", here, env);
                StreamWriter w = log;
                DataReceivedEventHandler on = delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    if (e.Data.StartsWith("victory-key ", StringComparison.Ordinal))
                    {
                        string key = e.Data.Substring(12).Trim();
                        Ui(delegate { GameKey(key); });
                    }
                    lock (w) { try { w.WriteLine(e.Data); } catch (ObjectDisposedException) { } }
                };
                p2.OutputDataReceived += on;
                p2.ErrorDataReceived += on;
                p2.Start();
                p2.BeginOutputReadLine(); p2.BeginErrorReadLine();
                game = p2;
                SetPriority();
                window = IntPtr.Zero;
                watch.Start();
                if (store.Get("modmenu", "0") == "1") StartModMenu(false);
            }
            catch (Exception e)
            {
                BackToLauncher("The title could not be started: " + e.Message);
            }
        }

        void BackToLauncher(string text)
        {
            watch.Stop();
            benchMinutes = 0;
            if (cacheFromWindow) { prepareOnly = false; cacheFromWindow = false; }
            if (preloading)
            {
                preloading = false;
                preload.Enabled = true;
                cancelPreload.Visible = false;
                cacheBar.Style = ProgressBarStyle.Continuous;
                cacheBar.Value = text.StartsWith("The cache is built", StringComparison.Ordinal) ? cacheBar.Maximum : 0;
                cacheStage.Text = text;
                RefreshData();
            }
            if (loading != null) { loading.Close(); loading = null; }
            if (menu != null) { menu.Close(); menu = null; }
            if (game != null) { try { game.Dispose(); } catch (Exception) { } game = null; }
            if (log != null) { lock (log) { log.Dispose(); } log = null; }
            window = IntPtr.Zero;
            status.Text = text;
            panel.Fill();
            Show();
            Activate();
        }

        // The last "Error: ..." line the game wrote, with a space in front; "" if none.
        string LastError()
        {
            try
            {
                // The game's output is read to its end first.
                if (game != null) game.WaitForExit();
                string found = "";
                using (FileStream f = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader r = new StreamReader(f))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                        if (line.StartsWith("Error: ", StringComparison.Ordinal)) found = line.Substring(7);
                }
                return found.Length > 0 ? "\n\n" + found + "\n\n" : "";
            }
            catch (Exception) { return ""; }
        }

        // ---- while the title runs (every 40 ms) ----

        void Watch()
        {
            if (game == null) return;
            if (game.HasExited)
            {
                int code = 0;
                try { code = game.ExitCode; } catch (InvalidOperationException) { }
                if (quitting) { Application.Exit(); return; }
                string finished = logPath;
                int bench = benchMinutes;
                BackToLauncher(window == IntPtr.Zero
                    ? "The title ended before its window appeared (code " + code + ")." + LastError() + " The rest is at the end of the newest log (Logs)."
                    : "The title ended (code " + code + "). Log: " + Path.GetFileName(logPath));
                AfterRun(finished, bench);
                return;
            }
            if (window == IntPtr.Zero)
            {
                game.Refresh();
                IntPtr h = game.MainWindowHandle;
                if (h == IntPtr.Zero) return;
                window = h;
                windowShownAt = DateTime.UtcNow;
                if (log != null) lock (log) { try { log.WriteLine("# window shown " + windowShownAt.ToString("o", CultureInfo.InvariantCulture)); } catch (ObjectDisposedException) { } }
                if (loading != null) { loading.Close(); loading = null; }
            }
            if (benchMinutes > 0 && (DateTime.UtcNow - windowShownAt).TotalSeconds >= benchMinutes * 60 + 30)
            {
                watch.Stop();
                EndGame();
                watch.Start();
            }
        }

        // A key the game's window was given (its line "victory-key F1" on standard output).
        void GameKey(string key)
        {
            if (game == null) return;
            if (key == "F1")
            {
                if (menu != null && menu.Visible) CloseMenu();
                else OpenMenu();
            }
            // F2 (diagnostics build): the frame being drawn is saved.
            else if (key == "F2" && Settings.Diag(store))
            {
                try
                {
                    Directory.CreateDirectory(Settings.CaptureDir);
                    File.WriteAllText(Path.Combine(Settings.CaptureDir, "go"), "go");
                    File.AppendAllText(Path.Combine(Settings.CaptureDir, "notes.txt"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " F2, log " + Path.GetFileName(logPath) + "\r\n");
                }
                catch (IOException) { }
            }
        }

        void SetPriority()
        {
            if (game == null) return;
            try
            {
                string p = store.Get("priority", "normal");
                game.PriorityClass = p == "high" ? ProcessPriorityClass.High : p == "above" ? ProcessPriorityClass.AboveNormal : ProcessPriorityClass.Normal;
            }
            catch (Exception) { }
        }

        void OpenMenu()
        {
            if (menu == null)
            {
                menu = new MenuForm(store, card);
                menu.Back += CloseMenu;
                menu.Changed += delegate(Opt o)
                {
                    if (o.Key == "priority") SetPriority();
                };
                menu.Restart += delegate { RestartGame(); };
                menu.Quit += delegate { quitting = true; EndGame(); };
            }
            menu.Refill();
            PlaceMenu();
            menu.Show();
            menu.Activate();
        }

        void PlaceMenu()
        {
            Rectangle m = window != IntPtr.Zero ? Screen.FromHandle(window).Bounds : Screen.PrimaryScreen.Bounds;
            menu.Location = new Point(m.Left + (m.Width - menu.Width) / 2, m.Top + (m.Height - menu.Height) / 2);
        }

        void CloseMenu()
        {
            if (menu != null) menu.Hide();
            if (window != IntPtr.Zero) Native.SetForegroundWindow(window);
        }

        // Asks the window to close, then ends the process (the title has no way out of its own).
        void EndGame()
        {
            if (menu != null) menu.Hide();
            Process p = game;
            if (p == null) return;
            try
            {
                if (!p.HasExited) { p.CloseMainWindow(); if (!p.WaitForExit(2500)) EndProcess(p); p.WaitForExit(5000); }
            }
            catch (Exception) { }
        }

        void RestartGame()
        {
            EndGame();
            BackToLauncher("");
            Play();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--selftest") { Updates.Test(); RunInfo.Test(); return; }
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool first;
            using (Mutex one = new Mutex(true, "FoxhoundLauncher-7c1e", out first))
            {
                if (!first)
                {
                    MessageBox.Show("Foxhound is running already (press F1 in the game for its settings).", "Foxhound", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.Run(new MainForm(args));
            }
        }
    }
}
