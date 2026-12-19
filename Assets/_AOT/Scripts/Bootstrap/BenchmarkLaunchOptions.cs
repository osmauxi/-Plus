using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;

namespace ProjectGame.Bootstrap
{
    public enum BenchmarkProcessRole : byte
    {
        None = 0,
        Host = 1,
        Client = 2,
    }

    public enum BenchmarkMonsterSpawnArea : byte
    {
        Automatic = 0,
        Ring = 1,
        Disc = 2,
        WholeRoom = 3,
    }

    public enum BenchmarkBackendSelection : byte
    {
        Default = 0,
        Managed = 1,
        Burst = 2,
    }

    public enum BenchmarkBurstScheduleSelection : byte
    {
        Default = 0,
        Auto = 1,
        Run = 2,
        Schedule = 3,
    }

    public static class BenchmarkProcessFocus
    {
#if UNITY_STANDALONE_WIN
        private static readonly uint CurrentProcessId = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        private const int SwRestore = 9;
        private const byte VkMenu = 0x12;
        private const uint KeyEventKeyUp = 0x0002;

        private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);
        private static readonly EnumWindowsCallback FindWindowCallback = FindCurrentProcessWindow;
        private static IntPtr _currentProcessWindow;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindowAsync(IntPtr window, int command);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BringWindowToTop(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr SetActiveWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachThreadInput(uint attachThread, uint attachToThread, bool attach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern void SwitchToThisWindow(IntPtr window, bool altTab);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);
#endif

        public static bool IsCurrentProcessForeground
        {
            get
            {
#if UNITY_STANDALONE_WIN
                IntPtr foreground = GetForegroundWindow();
                if (foreground == IntPtr.Zero)
                    return false;
                GetWindowThreadProcessId(foreground, out uint processId);
                return processId == CurrentProcessId;
#else
                return Application.isFocused;
#endif
            }
        }

        public static bool TryBringCurrentProcessToForeground()
        {
#if UNITY_STANDALONE_WIN
            if (IsCurrentProcessForeground)
                return true;

            _currentProcessWindow = IntPtr.Zero;
            EnumWindows(FindWindowCallback, IntPtr.Zero);
            IntPtr targetWindow = _currentProcessWindow;
            if (targetWindow == IntPtr.Zero)
                return false;

            IntPtr foregroundWindow = GetForegroundWindow();
            uint foregroundThread = foregroundWindow == IntPtr.Zero
                ? 0
                : GetWindowThreadProcessId(foregroundWindow, out _);
            uint currentThread = GetCurrentThreadId();
            bool attached = foregroundThread != 0 && foregroundThread != currentThread &&
                            AttachThreadInput(currentThread, foregroundThread, true);
            keybd_event(VkMenu, 0, 0, UIntPtr.Zero);
            try
            {
                ShowWindowAsync(targetWindow, SwRestore);
                BringWindowToTop(targetWindow);
                SetActiveWindow(targetWindow);
                SetFocus(targetWindow);
                SwitchToThisWindow(targetWindow, true);
                SetForegroundWindow(targetWindow);
            }
            finally
            {
                keybd_event(VkMenu, 0, KeyEventKeyUp, UIntPtr.Zero);
                if (attached)
                    AttachThreadInput(currentThread, foregroundThread, false);
            }
            return IsCurrentProcessForeground;
#else
            return Application.isFocused;
#endif
        }

#if UNITY_STANDALONE_WIN
        [AOT.MonoPInvokeCallback(typeof(EnumWindowsCallback))]
        private static bool FindCurrentProcessWindow(IntPtr window, IntPtr parameter)
        {
            GetWindowThreadProcessId(window, out uint processId);
            if (processId != CurrentProcessId || !IsWindowVisible(window))
                return true;
            _currentProcessWindow = window;
            return false;
        }
#endif
    }

    /// <summary>
    /// Player 启动时解析一次的压测参数。未显式传入 -benchmark 时不改变正式运行行为。
    /// </summary>
    public sealed class BenchmarkLaunchOptions
    {
        public static readonly int[] DefaultMonsterCounts = { 1024, 2048, 5012 };

        private static BenchmarkLaunchOptions _current;

        public static BenchmarkLaunchOptions Current =>
            _current ??= Parse(Environment.GetCommandLineArgs());

        public bool Enabled { get; private set; }
        public BenchmarkProcessRole Role { get; private set; }
        public BenchmarkProcessRole FocusRole { get; private set; }
        public string RunId { get; private set; } = string.Empty;
        public int MonsterCount { get; private set; } = DefaultMonsterCounts[0];
        public int RandomSeed { get; private set; } = 12345;
        public int RepeatIndex { get; private set; } = 1;
        public float WarmupSeconds { get; private set; } = 5f;
        public float CaptureSeconds { get; private set; } = 30f;
        public float StageTimeoutSeconds { get; private set; } = 120f;
        public BenchmarkMonsterSpawnArea MonsterSpawnArea { get; private set; } =
            BenchmarkMonsterSpawnArea.Automatic;
        public bool CaptureProfiler { get; private set; }
        public bool WeaponStress { get; private set; }
        public BenchmarkBackendSelection MonsterBackend { get; private set; }
        public BenchmarkBackendSelection WeaponBackend { get; private set; }
        public BenchmarkBurstScheduleSelection BurstSchedule { get; private set; }
        public string HostAddress { get; private set; } = "127.0.0.1";
        public ushort GamePort { get; private set; } = LanEndpoint.DefaultGamePort;
        public string ResultRoot { get; private set; } = string.Empty;
        public string ContentRoot { get; private set; } = string.Empty;

        public string RoleName => Role == BenchmarkProcessRole.Host ? "host" : "client";
        public string FocusRoleName => FocusRole == BenchmarkProcessRole.Host ? "host" : "client";
        public string PlayerId => $"benchmark-{RunId}-{RoleName}";
        public string CaseName => $"monsters-{MonsterCount}";

        public string RoleResultDirectory => Path.Combine(
            ResultRoot,
            "runs",
            RunId,
            CaseName,
            $"repeat-{RepeatIndex:D2}",
            $"focus-{FocusRoleName}",
            RoleName);

        public static BenchmarkLaunchOptions InitializeFromCommandLine()
        {
            BenchmarkLaunchOptions options = Current;
            if (!options.Enabled)
                return options;

            Application.runInBackground = true;
            int qualityIndex = Array.IndexOf(QualitySettings.names, "Performant");
            if (qualityIndex < 0)
                throw new InvalidOperationException("Benchmark 要求的 Performant 质量档不存在。");
            QualitySettings.SetQualityLevel(qualityIndex, true);
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            if (!Application.isBatchMode)
                Screen.SetResolution(1024, 768, FullScreenMode.Windowed);

            string cachePath = Path.Combine(
                Application.temporaryCachePath,
                "BenchmarkAssetBundleCache",
                options.RunId,
                options.CaseName,
                $"repeat-{options.RepeatIndex:D2}",
                $"focus-{options.FocusRoleName}",
                options.RoleName);
            Directory.CreateDirectory(cachePath);
            Caching.currentCacheForWriting = Caching.AddCache(cachePath);

            BenchmarkFileProtocol.WriteStatus(options, "bootstrap-start", "Benchmark 参数已解析");
            return options;
        }

        private static BenchmarkLaunchOptions Parse(string[] args)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool enabled = false;

            for (int index = 0; index < args.Length; index++)
            {
                string argument = args[index];
                if (string.Equals(argument, "-benchmark", StringComparison.OrdinalIgnoreCase))
                {
                    enabled = true;
                    continue;
                }

                if (!argument.StartsWith("-benchmark-", StringComparison.OrdinalIgnoreCase))
                    continue;

                int separator = argument.IndexOf('=');
                string key;
                string value;
                if (separator >= 0)
                {
                    key = argument.Substring(1, separator - 1);
                    value = argument.Substring(separator + 1);
                }
                else
                {
                    key = argument.Substring(1);
                    value = index + 1 < args.Length ? args[++index] : string.Empty;
                }

                values[key] = value;
            }

            var options = new BenchmarkLaunchOptions { Enabled = enabled };
            if (!enabled)
                return options;

            options.Role = (BenchmarkProcessRole)Enum.Parse(
                typeof(BenchmarkProcessRole),
                Require(values, "benchmark-role"),
                ignoreCase: true);
            options.FocusRole = (BenchmarkProcessRole)Enum.Parse(
                typeof(BenchmarkProcessRole),
                Require(values, "benchmark-focus"),
                ignoreCase: true);

            options.RunId = Require(values, "benchmark-run-id");
            options.MonsterCount = ReadInt(values, "benchmark-monsters", options.MonsterCount);
            options.RandomSeed = ReadInt(values, "benchmark-seed", options.RandomSeed);
            options.RepeatIndex = ReadInt(values, "benchmark-repeat", options.RepeatIndex);
            options.WarmupSeconds = ReadFloat(values, "benchmark-warmup", options.WarmupSeconds);
            options.CaptureSeconds = ReadFloat(values, "benchmark-duration", options.CaptureSeconds);
            options.StageTimeoutSeconds = ReadFloat(values, "benchmark-timeout", options.StageTimeoutSeconds);
            string spawnArea = Read(values, "benchmark-spawn-area", "automatic").Trim().Replace("-", string.Empty);
            options.MonsterSpawnArea = (BenchmarkMonsterSpawnArea)Enum.Parse(
                typeof(BenchmarkMonsterSpawnArea),
                spawnArea,
                ignoreCase: true);
            options.CaptureProfiler = ReadInt(values, "benchmark-profiler", 0) == 1;
            options.WeaponStress = ReadInt(values, "benchmark-weapon-stress", 0) == 1;
            options.MonsterBackend = ParseBackendSelection(Read(values, "benchmark-monster-backend", "default"));
            options.WeaponBackend = ParseBackendSelection(Read(values, "benchmark-weapon-backend", "default"));
            options.BurstSchedule = ParseBurstScheduleSelection(Read(values, "benchmark-burst-mode", "default"));
            options.HostAddress = Read(values, "benchmark-host", options.HostAddress).Trim();
            options.GamePort = (ushort)ReadInt(values, "benchmark-port", options.GamePort);

            string defaultRoot = Path.Combine(
                Directory.GetParent(Application.dataPath).FullName,
                "BenchmarkResults");
            options.ResultRoot = Path.GetFullPath(Read(values, "benchmark-result-root", defaultRoot));

            string contentRoot = Read(values, "benchmark-content-root", string.Empty).Trim();
            options.ContentRoot = string.IsNullOrEmpty(contentRoot)
                ? string.Empty
                : Path.GetFullPath(contentRoot);

            Directory.CreateDirectory(options.RoleResultDirectory);
            return options;
        }

        private static string Require(IReadOnlyDictionary<string, string> values, string key)
        {
            string value = Read(values, key, string.Empty).Trim();
            if (string.IsNullOrEmpty(value))
                throw new ArgumentException($"Benchmark 缺少参数：-{key}");
            return value;
        }

        private static string Read(
            IReadOnlyDictionary<string, string> values,
            string key,
            string fallback) =>
            values.TryGetValue(key, out string value) ? value : fallback;

        private static int ReadInt(
            IReadOnlyDictionary<string, string> values,
            string key,
            int fallback)
        {
            string raw = Read(values, key, string.Empty);
            return string.IsNullOrWhiteSpace(raw)
                ? fallback
                : int.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        private static float ReadFloat(
            IReadOnlyDictionary<string, string> values,
            string key,
            float fallback)
        {
            string raw = Read(values, key, string.Empty);
            return string.IsNullOrWhiteSpace(raw)
                ? fallback
                : float.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static BenchmarkBackendSelection ParseBackendSelection(string raw)
        {
            string normalized = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(normalized) ||
                string.Equals(normalized, "default", StringComparison.OrdinalIgnoreCase))
                return BenchmarkBackendSelection.Default;
            if (string.Equals(normalized, "managed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "soa", StringComparison.OrdinalIgnoreCase))
                return BenchmarkBackendSelection.Managed;
            if (string.Equals(normalized, "burst", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "native", StringComparison.OrdinalIgnoreCase))
                return BenchmarkBackendSelection.Burst;
            throw new ArgumentException($"未支持的压测后端参数：{raw}（可选 default/managed/burst）");
        }

        private static BenchmarkBurstScheduleSelection ParseBurstScheduleSelection(string raw)
        {
            string normalized = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(normalized) ||
                string.Equals(normalized, "default", StringComparison.OrdinalIgnoreCase))
                return BenchmarkBurstScheduleSelection.Default;
            if (string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase))
                return BenchmarkBurstScheduleSelection.Auto;
            if (string.Equals(normalized, "run", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "sync", StringComparison.OrdinalIgnoreCase))
                return BenchmarkBurstScheduleSelection.Run;
            if (string.Equals(normalized, "schedule", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "parallel", StringComparison.OrdinalIgnoreCase))
                return BenchmarkBurstScheduleSelection.Schedule;
            throw new ArgumentException($"未支持的 Burst 调度参数：{raw}（可选 default/auto/run/schedule）");
        }
    }
}
