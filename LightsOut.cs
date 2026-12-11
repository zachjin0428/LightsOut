using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using WinTimer = System.Windows.Forms.Timer;

namespace LightsOut
{
    internal static class Program
    {
        internal const string Version = "1.2.0";
        internal const string PowerSaverGuid = "a1841308-3541-4fab-bc81-f71556f20b4a";
        internal const string BalancedGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
        internal const string HighPerformanceGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
        internal const string SubProcessor = "54533251-82be-4824-96c1-47b60b740d00";
        internal const string ProcThrottleMax = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        internal const string SysCoolPolicy = "94d3a615-a899-4ac5-ae2b-e4d8f634367f";
        internal const string PerfBoostMode = "be337238-0d82-4146-a960-4f3749d470c7";
        internal const string TempSchemeName = "LightsOut Saver (temporary)";
        private const string MutexName = @"Local\LightsOut_6E3A0F8B_4C2D_4F1A_9B7E_2D5C8A1F0E43";

        internal static readonly string AppDir = AppDomain.CurrentDomain.BaseDirectory;
        internal static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LightsOut");
        internal static readonly string StatePath = Path.Combine(DataDir, "state.ini");
        internal static readonly string LogPath = Path.Combine(DataDir, "lightsout.log");
        internal static readonly string ConfigPath = Path.Combine(AppDir, "lightsout.ini");

        internal static PowerSessionState ActiveState;
        private static OverlayContext overlay;
        private static readonly object logLock = new object();
        private static readonly object restoreLock = new object();

        [STAThread]
        private static int Main(string[] args)
        {
            bool isRestore = HasFlag(args, "--restore");
            bool quiet = HasFlag(args, "--quiet");
            bool selfTest = HasFlag(args, "--self-test");
            bool noPower = HasFlag(args, "--no-power");
            int testSeconds = GetTestSeconds(args);

            if (!IsAdministrator())
            {
                RelaunchElevated(args);
                return 0;
            }

            try { Directory.CreateDirectory(DataDir); } catch { }
            TrimLog();
            Log("============================================================");
            Log("LightsOut v" + Version + " 启动");
            Log("参数: " + JoinArgs(args));

            EnableDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += OnThreadException;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

            Mutex mutex = null;
            bool ownsMutex = true;
            try
            {
                bool createdNew;
                mutex = new Mutex(true, MutexName, out createdNew);
                ownsMutex = createdNew;
            }
            catch (Exception ex)
            {
                Log("创建互斥体失败，继续运行: " + ex.Message);
            }

            if (!ownsMutex)
            {
                Log("已有实例在运行，退出。");
                if (mutex != null)
                {
                    try { mutex.Dispose(); } catch { }
                }
                return 0;
            }

            try
            {
                RegisterExitHandlers();

                if (isRestore)
                {
                    bool restored = PowerManager.RestoreSaved();
                    if (!quiet)
                    {
                        if (restored) ShowInfo("电源方案已恢复。\n如果配置了风扇恢复脚本，也已执行。");
                        else ShowWarning("恢复未完成。\n请查看日志：\n" + LogPath);
                    }
                    return restored ? 0 : 1;
                }

                Config config = Config.Load();

                if (File.Exists(StatePath))
                {
                    Log("发现未完成的会话，先尝试恢复。");
                    bool staleOk = PowerManager.RestoreSaved();
                    if (!staleOk)
                    {
                        Log("上次会话恢复失败，停止启动。");
                        ShowWarning("上次的电源方案未能恢复。\n请先运行“恢复.bat”，或查看日志：\n" + LogPath);
                        return 1;
                    }
                }

                if (selfTest)
                {
                    bool ok = PowerManager.SelfTest(config);
                    return ok ? 0 : 1;
                }

                if (testSeconds > 0)
                {
                    Log("测试模式：全流程运行 " + testSeconds + " 秒后自动退出。");
                }

                if (!noPower)
                {
                    ActiveState = PowerManager.Begin(config);
                }
                else
                {
                    Log("--no-power：不修改电源方案和风扇。");
                }

                RunOverlay(testSeconds);
                return 0;
            }
            catch (Exception ex)
            {
                Log("致命错误: " + ex.ToString());
                return 1;
            }
            finally
            {
                if (!isRestore && !selfTest)
                {
                    bool restored = PowerManager.RestoreCurrent();
                    if (!restored)
                    {
                        Log("退出恢复不完整，请运行恢复.bat。");
                        if (!quiet)
                        {
                            try
                            {
                                ShowWarning("部分电源设置未能恢复。\n请运行“恢复.bat”，或重启电脑。\n\n日志：\n" + LogPath);
                            }
                            catch { }
                        }
                    }
                }

                ActiveState = null;

                if (mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                    try { mutex.Dispose(); } catch { }
                }
            }
        }

        internal static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                lock (logLock)
                {
                    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch { }
        }

        internal static string Truncate(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (text.Length <= maxLength) return text;
            return text.Substring(0, maxLength) + "...(truncated)";
        }

        internal static void RequestExit()
        {
            Log("EXIT_REQUEST");
            OverlayContext context = overlay;
            if (context != null)
            {
                context.RequestExit();
            }
            else
            {
                Application.Exit();
            }
        }

        internal static void TryRestoreQuietly(string reason)
        {
            try
            {
                if (ActiveState == null && !File.Exists(StatePath)) return;
                Log("通过 " + reason + " 触发恢复。");
                PowerManager.RestoreCurrent();
            }
            catch (Exception ex)
            {
                Log("通过 " + reason + " 恢复失败: " + ex.Message);
            }
        }

        private static void OnThreadException(object sender, ThreadExceptionEventArgs e)
        {
            Log("UI 异常: " + (e.Exception != null ? e.Exception.ToString() : "unknown"));
            RequestExit();
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Log("未处理异常: " + (e.ExceptionObject != null ? e.ExceptionObject.ToString() : "unknown"));
        }

        private static void RegisterExitHandlers()
        {
            try
            {
                SystemEvents.SessionEnding += delegate(object sender, SessionEndingEventArgs e)
                {
                    TryRestoreQuietly("SessionEnding");
                };
            }
            catch (Exception ex)
            {
                Log("无法注册 SessionEnding: " + ex.Message);
            }

            try
            {
                AppDomain.CurrentDomain.ProcessExit += delegate(object sender, EventArgs e)
                {
                    TryRestoreQuietly("ProcessExit");
                };
            }
            catch (Exception ex)
            {
                Log("无法注册 ProcessExit: " + ex.Message);
            }
        }

        private static void RunOverlay(int autoExitSeconds)
        {
            bool keepAwake = false;
            try
            {
                Config config = Config.Load();
                if (config.KeepDisplayOn)
                {
                    Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED | Native.ES_DISPLAY_REQUIRED);
                    keepAwake = true;
                    Log("已请求保持显示器和系统唤醒。");
                }

                using (OverlayContext context = new OverlayContext(autoExitSeconds))
                {
                    overlay = context;
                    Application.Run(context);
                }
            }
            finally
            {
                overlay = null;
                if (keepAwake)
                {
                    Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
                    Log("已取消唤醒请求。");
                }
            }
        }

        private static void EnableDpiAwareness()
        {
            try
            {
                if (Native.SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch { }
            try { Native.SetProcessDPIAware(); } catch { }
        }

        private static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private static void RelaunchElevated(string[] args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Application.ExecutablePath;
                psi.Arguments = JoinArgs(args);
                psi.WorkingDirectory = AppDir;
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                Log("请求管理员权限失败或被取消: " + ex.Message);
                try
                {
                    MessageBox.Show("LightsOut 需要管理员权限才能修改电源方案。\n\n" + ex.Message, "LightsOut", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                catch { }
            }
        }

        private static bool HasFlag(string[] args, string flag)
        {
            if (args == null) return false;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static int GetTestSeconds(string[] args)
        {
            if (args == null) return 0;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--test", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length)
                    {
                        int seconds;
                        if (int.TryParse(args[i + 1], out seconds) && seconds > 0) return Math.Min(seconds, 3600);
                    }
                    return 3;
                }
                if (arg != null && arg.StartsWith("--test=", StringComparison.OrdinalIgnoreCase))
                {
                    int seconds;
                    if (int.TryParse(arg.Substring(7), out seconds) && seconds > 0) return Math.Min(seconds, 3600);
                }
            }
            return 0;
        }

        private static string JoinArgs(string[] args)
        {
            if (args == null || args.Length == 0) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                string arg = args[i] ?? "";
                bool needsQuotes = arg.Length == 0 || arg.IndexOf(' ') >= 0 || arg.IndexOf('\t') >= 0;
                if (needsQuotes)
                {
                    sb.Append('"');
                    sb.Append(arg);
                    sb.Append('"');
                }
                else
                {
                    sb.Append(arg);
                }
            }
            return sb.ToString();
        }

        private static void TrimLog()
        {
            try
            {
                FileInfo info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 1024 * 1024)
                {
                    string oldPath = LogPath + ".old";
                    try { if (File.Exists(oldPath)) File.Delete(oldPath); } catch { }
                    try { File.Move(LogPath, oldPath); } catch { try { File.Delete(LogPath); } catch { } }
                }
            }
            catch { }
        }

        private static void ShowInfo(string text)
        {
            try { MessageBox.Show(text, "LightsOut", MessageBoxButtons.OK, MessageBoxIcon.Information); } catch { }
        }

        private static void ShowWarning(string text)
        {
            try { MessageBox.Show(text, "LightsOut", MessageBoxButtons.OK, MessageBoxIcon.Warning); } catch { }
        }
    }

    internal sealed class Config
    {
        internal int CpuMaxPercent;
        internal bool PassiveCooling;
        internal bool DisableBoost;
        internal bool KeepDisplayOn;
        internal bool RunFanHooks;
        internal string FanQuietScript;
        internal string FanRestoreScript;
        internal int FanHookTimeoutSeconds;

        internal Config()
        {
            CpuMaxPercent = 25;
            PassiveCooling = true;
            DisableBoost = true;
            KeepDisplayOn = true;
            RunFanHooks = true;
            FanQuietScript = "fan-quiet.cmd";
            FanRestoreScript = "fan-restore.cmd";
            FanHookTimeoutSeconds = 20;
        }

        internal static Config Load()
        {
            Config config = new Config();
            try
            {
                if (!File.Exists(Program.ConfigPath)) return config;
                string[] lines = File.ReadAllLines(Program.ConfigPath, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    switch (key.ToLowerInvariant())
                    {
                        case "cpumaxpercent":
                            int cpu;
                            if (int.TryParse(value, out cpu)) config.CpuMaxPercent = Math.Max(5, Math.Min(100, cpu));
                            break;
                        case "passivecooling":
                            config.PassiveCooling = ParseBool(value, config.PassiveCooling);
                            break;
                        case "disableboost":
                            config.DisableBoost = ParseBool(value, config.DisableBoost);
                            break;
                        case "keepdisplayon":
                            config.KeepDisplayOn = ParseBool(value, config.KeepDisplayOn);
                            break;
                        case "runfanhooks":
                            config.RunFanHooks = ParseBool(value, config.RunFanHooks);
                            break;
                        case "fanquietscript":
                            config.FanQuietScript = value;
                            break;
                        case "fanrestorescript":
                            config.FanRestoreScript = value;
                            break;
                        case "fanhooktimeoutseconds":
                            int timeout;
                            if (int.TryParse(value, out timeout)) config.FanHookTimeoutSeconds = Math.Max(3, Math.Min(120, timeout));
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Program.Log("读取配置失败: " + ex.Message);
            }
            return config;
        }

        private static bool ParseBool(string value, bool fallback)
        {
            if (value == null) return fallback;
            string text = value.Trim().ToLowerInvariant();
            if (text == "1" || text == "true" || text == "yes" || text == "on" || text == "是" || text == "开") return true;
            if (text == "0" || text == "false" || text == "no" || text == "off" || text == "否" || text == "关") return false;
            return fallback;
        }
    }

    internal sealed class PowerSessionState
    {
        internal string OriginalScheme;
        internal string TempScheme;
        internal bool TempCreated;
        internal bool FanHookStarted;
        internal string FanRestorePath;

        internal PowerSessionState()
        {
            OriginalScheme = "";
            TempScheme = "";
            TempCreated = true;
            FanHookStarted = false;
            FanRestorePath = "";
        }

        internal static PowerSessionState Load()
        {
            try
            {
                if (!File.Exists(Program.StatePath)) return null;
                Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string[] lines = File.ReadAllLines(Program.StatePath, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    if (!values.ContainsKey(key)) values[key] = value;
                }

                string pending;
                if (!values.TryGetValue("pending", out pending) || pending != "1") return null;

                PowerSessionState state = new PowerSessionState();
                state.OriginalScheme = ReadGuid(values, "original");
                state.TempScheme = ReadGuid(values, "temp");
                state.TempCreated = ReadBool(values, "temp_created", true);
                state.FanHookStarted = ReadBool(values, "fan", false);
                string restore;
                if (values.TryGetValue("fan_restore", out restore)) state.FanRestorePath = restore;
                return state;
            }
            catch (Exception ex)
            {
                Program.Log("读取状态文件失败: " + ex.Message);
                return null;
            }
        }

        internal void Save()
        {
            try
            {
                Directory.CreateDirectory(Program.DataDir);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("pending=1");
                sb.AppendLine("original=" + OriginalScheme);
                sb.AppendLine("temp=" + TempScheme);
                sb.AppendLine("temp_created=" + (TempCreated ? "1" : "0"));
                sb.AppendLine("fan=" + (FanHookStarted ? "1" : "0"));
                sb.AppendLine("fan_restore=" + FanRestorePath);
                sb.AppendLine("created_utc=" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"));
                File.WriteAllText(Program.StatePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Program.Log("写入状态文件失败: " + ex.Message);
            }
        }

        internal static void Delete()
        {
            try
            {
                if (File.Exists(Program.StatePath)) File.Delete(Program.StatePath);
            }
            catch { }
        }

        private static string ReadGuid(Dictionary<string, string> values, string key)
        {
            string raw;
            if (!values.TryGetValue(key, out raw)) return "";
            Match match = Regex.Match(raw, "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");
            return match.Success ? raw.ToLowerInvariant() : "";
        }

        private static bool ReadBool(Dictionary<string, string> values, string key, bool fallback)
        {
            string raw;
            if (!values.TryGetValue(key, out raw)) return fallback;
            return raw == "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class ProcResult
    {
        internal int ExitCode;
        internal string StdOut = "";
        internal string StdErr = "";
        internal bool TimedOut;

        internal string AllText()
        {
            return (StdOut + "\n" + StdErr).Trim();
        }
    }

    internal static class PowerManager
    {
        private static readonly Regex GuidRegex = new Regex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);
        private static readonly string PowerCfgExe = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
        private static readonly object Gate = new object();

        internal static PowerSessionState Begin(Config config)
        {
            PowerSessionState state = new PowerSessionState();
            state.OriginalScheme = GetActiveScheme();
            if (string.IsNullOrEmpty(state.OriginalScheme))
            {
                Program.Log("无法读取当前电源方案，跳过电源修改。");
                return state;
            }

            state.Save();
            Program.Log("原电源方案: " + state.OriginalScheme);

            string temp = DuplicateScheme(Program.PowerSaverGuid);
            if (string.IsNullOrEmpty(temp)) temp = DuplicateScheme(state.OriginalScheme);

            if (!string.IsNullOrEmpty(temp))
            {
                state.TempScheme = temp;
                state.TempCreated = true;
                state.Save();
                Program.Log("已创建临时电源方案: " + temp);
                RunPowerCfg("/changename", temp, Program.TempSchemeName, "Temporary power plan managed by LightsOut");
                ApplySaverSettings(temp, config);
                ProcResult activate = RunPowerCfg("/setactive", temp);
                if (activate.ExitCode == 0) Program.Log("POWER_TEMP_ACTIVE " + temp);
                else Program.Log("激活临时节能方案失败。");
            }
            else
            {
                Program.Log("无法复制电源方案，尝试直接切换到内置“节能”方案。");
                ProcResult activate = RunPowerCfg("/setactive", Program.PowerSaverGuid);
                if (activate.ExitCode == 0)
                {
                    state.TempScheme = Program.PowerSaverGuid;
                    state.TempCreated = false;
                    state.Save();
                    Program.Log("POWER_SAVER_ACTIVE " + Program.PowerSaverGuid);
                }
                else
                {
                    Program.Log("电源方案未修改，仅运行黑屏。");
                }
            }

            if (config.RunFanHooks)
            {
                string quiet = ResolveHook(config.FanQuietScript);
                string restore = ResolveHook(config.FanRestoreScript);
                if (!string.IsNullOrEmpty(quiet) && File.Exists(quiet))
                {
                    state.FanHookStarted = true;
                    state.FanRestorePath = restore;
                    state.Save();
                    Program.Log("运行风扇安静脚本: " + quiet);
                    bool started = RunHook(quiet, config.FanHookTimeoutSeconds, "quiet");
                    if (!started)
                    {
                        state.FanHookStarted = false;
                        state.FanRestorePath = "";
                        state.Save();
                        Program.Log("风扇安静脚本未启动。");
                    }
                }
                else
                {
                    Program.Log("未配置风扇安静脚本（可选）。");
                }
            }

            return state;
        }

        internal static bool RestoreSaved()
        {
            lock (Gate)
            {
                PowerSessionState state = PowerSessionState.Load();
                if (state == null) return true;
                return RestoreState(state);
            }
        }

        internal static bool RestoreCurrent()
        {
            lock (Gate)
            {
                PowerSessionState state = Program.ActiveState;
                if (state == null) state = PowerSessionState.Load();
                if (state == null) return true;
                return RestoreState(state);
            }
        }

        private static bool RestoreState(PowerSessionState state)
        {
            Program.Log("开始恢复电源设置...");
            bool ok = true;

            if (!string.IsNullOrEmpty(state.TempScheme))
            {
                bool switched = false;
                if (!string.IsNullOrEmpty(state.OriginalScheme) && SchemeExists(state.OriginalScheme))
                {
                    ProcResult result = RunPowerCfg("/setactive", state.OriginalScheme);
                    switched = result.ExitCode == 0;
                }

                if (!switched)
                {
                    Program.Log("原电源方案不可用，回退到“平衡”方案。");
                    ProcResult fallback = RunPowerCfg("/setactive", Program.BalancedGuid);
                    if (fallback.ExitCode != 0) ok = false;
                }

                string active = GetActiveScheme();
                Program.Log("当前电源方案: " + active);
                if (string.Equals(active, state.TempScheme, StringComparison.OrdinalIgnoreCase))
                {
                    Program.Log("仍处于临时方案，恢复未完成。");
                    ok = false;
                }

                if (state.TempCreated
                    && !string.Equals(state.TempScheme, Program.PowerSaverGuid, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(state.TempScheme, Program.BalancedGuid, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(state.TempScheme, Program.HighPerformanceGuid, StringComparison.OrdinalIgnoreCase))
                {
                    ProcResult delete = RunPowerCfg("/delete", state.TempScheme);
                    if (delete.ExitCode != 0 && SchemeExists(state.TempScheme))
                    {
                        Program.Log("删除临时电源方案失败: " + state.TempScheme);
                        ok = false;
                    }
                    else
                    {
                        Program.Log("临时电源方案已删除。");
                    }
                }
            }

            if (state.FanHookStarted)
            {
                string restore = state.FanRestorePath;
                if (!string.IsNullOrEmpty(restore) && File.Exists(restore))
                {
                    Program.Log("运行风扇恢复脚本: " + restore);
                    bool started = RunHook(restore, 30, "restore");
                    if (!started) Program.Log("风扇恢复脚本启动失败，请手动恢复风扇设置。");
                }
                else
                {
                    Program.Log("未找到风扇恢复脚本，请手动恢复风扇设置。");
                }
            }

            if (ok)
            {
                PowerSessionState.Delete();
                if (object.ReferenceEquals(Program.ActiveState, state)) Program.ActiveState = null;
                Program.Log("电源恢复完成。");
            }
            else
            {
                Program.Log("电源恢复未完成，保留状态文件以便重试。");
            }
            return ok;
        }

        internal static bool SelfTest(Config config)
        {
            Program.Log("自检开始。");
            config.RunFanHooks = false;
            string before = GetActiveScheme();
            bool ok = !string.IsNullOrEmpty(before);
            PowerSessionState state = null;

            try
            {
                state = Begin(config);
                string active = GetActiveScheme();
                if (string.IsNullOrEmpty(state.TempScheme))
                {
                    Program.Log("自检失败：未创建或切换到节能方案。");
                    ok = false;
                }
                else if (!string.Equals(active, state.TempScheme, StringComparison.OrdinalIgnoreCase))
                {
                    Program.Log("自检失败：活动方案不匹配。active=" + active + " expected=" + state.TempScheme);
                    ok = false;
                }
                else
                {
                    Program.Log("自检：节能方案已激活。");
                }
            }
            catch (Exception ex)
            {
                Program.Log("自检异常: " + ex.ToString());
                ok = false;
            }
            finally
            {
                lock (Gate)
                {
                    if (state != null)
                    {
                        if (!RestoreState(state)) ok = false;
                    }
                    else if (File.Exists(Program.StatePath))
                    {
                        PowerSessionState loaded = PowerSessionState.Load();
                        if (loaded != null && !RestoreState(loaded)) ok = false;
                    }
                }
            }

            string after = GetActiveScheme();
            if (!string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
            {
                Program.Log("自检失败：恢复后的活动方案不匹配。before=" + before + " after=" + after);
                ok = false;
            }

            Program.Log("自检结果: " + (ok ? "PASS" : "FAIL"));
            return ok;
        }

        private static string GetActiveScheme()
        {
            ProcResult result = RunPowerCfg("/getactivescheme");
            Match match = GuidRegex.Match(result.AllText());
            return match.Success ? match.Value.ToLowerInvariant() : "";
        }

        private static string DuplicateScheme(string source)
        {
            if (string.IsNullOrEmpty(source)) return "";
            ProcResult result = RunPowerCfg("-duplicatescheme", source);
            if (result.ExitCode != 0) return "";
            string text = result.StdOut + "\n" + result.StdErr;
            MatchCollection matches = GuidRegex.Matches(text);
            for (int i = 0; i < matches.Count; i++)
            {
                string guid = matches[i].Value.ToLowerInvariant();
                if (!string.Equals(guid, source, StringComparison.OrdinalIgnoreCase)) return guid;
            }
            return "";
        }

        private static bool SchemeExists(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return false;
            ProcResult result = RunPowerCfg("/list");
            MatchCollection matches = GuidRegex.Matches(result.AllText());
            for (int i = 0; i < matches.Count; i++)
            {
                if (string.Equals(matches[i].Value, guid, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static void ApplySaverSettings(string scheme, Config config)
        {
            int cpu = Math.Max(5, Math.Min(100, config.CpuMaxPercent));
            SetSchemeValue(scheme, Program.ProcThrottleMax, false, cpu);
            SetSchemeValue(scheme, Program.ProcThrottleMax, true, cpu);

            if (config.PassiveCooling)
            {
                SetSchemeValue(scheme, Program.SysCoolPolicy, false, 1);
                SetSchemeValue(scheme, Program.SysCoolPolicy, true, 1);
            }

            if (config.DisableBoost)
            {
                SetSchemeValue(scheme, Program.PerfBoostMode, false, 0);
                SetSchemeValue(scheme, Program.PerfBoostMode, true, 0);
            }
        }

        private static void SetSchemeValue(string scheme, string setting, bool dc, int value)
        {
            ProcResult result;
            if (dc)
            {
                result = RunPowerCfg("/setdcvalueindex", scheme, Program.SubProcessor, setting, value.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                result = RunPowerCfg("/setacvalueindex", scheme, Program.SubProcessor, setting, value.ToString(CultureInfo.InvariantCulture));
            }
            if (result.ExitCode != 0)
            {
                Program.Log("设置电源参数失败: " + setting + " = " + value);
            }
        }

        private static string ResolveHook(string configured)
        {
            if (string.IsNullOrEmpty(configured)) return "";
            string expanded = Environment.ExpandEnvironmentVariables(configured.Trim());
            try
            {
                if (Path.IsPathRooted(expanded)) return Path.GetFullPath(expanded);
                return Path.GetFullPath(Path.Combine(Program.AppDir, expanded));
            }
            catch
            {
                return "";
            }
        }

        private static bool RunHook(string path, int timeoutSeconds, string tag)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                string comspec = Environment.GetEnvironmentVariable("ComSpec");
                if (string.IsNullOrEmpty(comspec)) comspec = Path.Combine(Environment.SystemDirectory, "cmd.exe");

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = comspec;
                psi.Arguments = "/d /s /c \"\"" + path + "\"\"";
                psi.WorkingDirectory = Program.AppDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.Default;
                psi.StandardErrorEncoding = Encoding.Default;

                using (Process process = new Process())
                {
                    process.StartInfo = psi;
                    StringBuilder output = new StringBuilder();
                    StringBuilder errors = new StringBuilder();
                    process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) { lock (output) output.AppendLine(e.Data); }
                    };
                    process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) { lock (errors) errors.AppendLine(e.Data); }
                    };

                    if (!process.Start()) return false;
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    bool exited = process.WaitForExit(Math.Max(3, timeoutSeconds) * 1000);
                    if (!exited)
                    {
                        Program.Log("风扇 " + tag + " 脚本超时，终止进程树。");
                        KillProcessTree(process.Id);
                        try { process.WaitForExit(2000); } catch { }
                    }
                    else
                    {
                        process.WaitForExit();
                    }

                    string stdout;
                    lock (output) stdout = output.ToString().Trim();
                    string stderr;
                    lock (errors) stderr = errors.ToString().Trim();
                    if (stdout.Length > 0) Program.Log("风扇 " + tag + " 脚本输出: " + Program.Truncate(stdout, 1600));
                    if (stderr.Length > 0) Program.Log("风扇 " + tag + " 脚本错误: " + Program.Truncate(stderr, 1600));
                    Program.Log("风扇 " + tag + " 脚本结束。exit=" + (exited ? process.ExitCode.ToString(CultureInfo.InvariantCulture) : "timeout"));
                    return true;
                }
            }
            catch (Exception ex)
            {
                Program.Log("风扇 " + tag + " 脚本执行失败: " + ex.Message);
                return false;
            }
        }

        private static void KillProcessTree(int pid)
        {
            try
            {
                string taskkill = Path.Combine(Environment.SystemDirectory, "taskkill.exe");
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = taskkill;
                psi.Arguments = "/PID " + pid.ToString(CultureInfo.InvariantCulture) + " /T /F";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process process = Process.Start(psi))
                {
                    if (process != null) process.WaitForExit(3000);
                }
            }
            catch { }
        }

        private static ProcResult RunPowerCfg(params string[] args)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                string arg = args[i];
                if (arg == null) arg = "";
                if (arg.Length == 0 || arg.IndexOf(' ') >= 0 || arg.IndexOf('\t') >= 0) sb.Append('"').Append(arg).Append('"');
                else sb.Append(arg);
            }

            ProcResult result = RunProcess(PowerCfgExe, sb.ToString(), 15000);
            if (result.ExitCode != 0 || result.TimedOut)
            {
                Program.Log("powercfg " + sb.ToString() + " 失败: exit=" + result.ExitCode + (result.TimedOut ? " 超时" : "") + " " + Program.Truncate(result.AllText(), 1200));
            }
            return result;
        }

        private static ProcResult RunProcess(string fileName, string arguments, int timeoutMs)
        {
            ProcResult result = new ProcResult();
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = fileName;
                psi.Arguments = arguments;
                psi.WorkingDirectory = Program.AppDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.Default;
                psi.StandardErrorEncoding = Encoding.Default;

                using (Process process = new Process())
                {
                    process.StartInfo = psi;
                    StringBuilder stdout = new StringBuilder();
                    StringBuilder stderr = new StringBuilder();
                    process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) { lock (stdout) stdout.AppendLine(e.Data); }
                    };
                    process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) { lock (stderr) stderr.AppendLine(e.Data); }
                    };

                    if (!process.Start())
                    {
                        result.ExitCode = -1;
                        result.StdErr = "进程启动失败。";
                        return result;
                    }

                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    if (!process.WaitForExit(timeoutMs))
                    {
                        result.TimedOut = true;
                        try { process.Kill(); } catch { }
                        try { process.WaitForExit(2000); } catch { }
                        result.ExitCode = -2;
                    }
                    else
                    {
                        process.WaitForExit();
                        result.ExitCode = process.ExitCode;
                    }

                    lock (stdout) result.StdOut = stdout.ToString();
                    lock (stderr) result.StdErr = stderr.ToString();
                }
            }
            catch (Exception ex)
            {
                result.ExitCode = -3;
                result.StdErr = ex.Message;
            }
            return result;
        }
    }

    internal sealed class OverlayContext : ApplicationContext
    {
        private const double RingHoldSeconds = 5.0;

        private readonly List<OverlayForm> forms = new List<OverlayForm>();
        private readonly Cursor blankCursor;
        private readonly Native.LowLevelKeyboardProc hookProc;
        private readonly Native.LowLevelKeyboardProc mouseHookProc;
        private WinTimer topmostTimer;
        private WinTimer autoExitTimer;
        private WinTimer ringTimer;
        private WinTimer cursorTimer;
        private IntPtr hook = IntPtr.Zero;
        private IntPtr mouseHook = IntPtr.Zero;
        private OverlayForm ringTarget;
        private Stopwatch ringStopwatch;
        private bool ringActive;
        private bool exiting;

        internal OverlayContext(int autoExitSeconds)
        {
            blankCursor = CreateBlankCursor();
            hookProc = new Native.LowLevelKeyboardProc(KeyboardHookCallback);
            mouseHookProc = new Native.LowLevelKeyboardProc(MouseHookCallback);

            Screen[] screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
            {
                try
                {
                    OverlayForm form = new OverlayForm(screens[i], blankCursor);
                    form.FormClosing += OnFormClosing;
                    forms.Add(form);
                }
                catch (Exception ex)
                {
                    Program.Log("创建显示器黑层失败: " + ex.Message);
                }
            }

            for (int i = 0; i < forms.Count; i++)
            {
                try { forms[i].Show(); } catch (Exception ex) { Program.Log("显示黑层失败: " + ex.Message); }
            }
            if (forms.Count > 0)
            {
                try { forms[0].Activate(); } catch { }
            }

            topmostTimer = new WinTimer();
            topmostTimer.Interval = 1000;
            topmostTimer.Tick += TopmostTimerTick;
            topmostTimer.Start();

            if (blankCursor != null) Native.SetCursor(blankCursor.Handle);
            cursorTimer = new WinTimer();
            cursorTimer.Interval = 100;
            cursorTimer.Tick += CursorTimerTick;
            cursorTimer.Start();

            hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, hookProc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) Program.Log("全局键盘钩子安装失败，ESC 仅在黑层获得焦点时有效。错误=" + Marshal.GetLastWin32Error());

            mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseHookProc, Native.GetModuleHandle(null), 0);
            if (mouseHook == IntPtr.Zero) Program.Log("全局鼠标钩子安装失败，鼠标拦截和右键长按退出不可用。错误=" + Marshal.GetLastWin32Error());
            Program.Log("INPUT_HOOKS keyboard=" + (hook != IntPtr.Zero ? "1" : "0") + " mouse=" + (mouseHook != IntPtr.Zero ? "1" : "0"));

            if (autoExitSeconds > 0)
            {
                autoExitTimer = new WinTimer();
                autoExitTimer.Interval = Math.Max(1, autoExitSeconds) * 1000;
                autoExitTimer.Tick += AutoExitTimerTick;
                autoExitTimer.Start();
            }
            else if (forms.Count == 0)
            {
                autoExitTimer = new WinTimer();
                autoExitTimer.Interval = 200;
                autoExitTimer.Tick += AutoExitTimerTick;
                autoExitTimer.Start();
            }

            Program.Log("OVERLAY_SHOWN screens=" + forms.Count);
        }

        internal void RequestExit()
        {
            if (exiting) return;
            try
            {
                if (forms.Count > 0 && forms[0].IsHandleCreated)
                {
                    forms[0].BeginInvoke(new Action(Exit));
                }
                else
                {
                    Exit();
                }
            }
            catch
            {
                Exit();
            }
        }

        private void Exit()
        {
            if (exiting) return;
            exiting = true;
            Program.Log("隐藏黑层并退出。");
            try { if (topmostTimer != null) topmostTimer.Stop(); } catch { }
            try { if (autoExitTimer != null) autoExitTimer.Stop(); } catch { }
            try { if (ringTimer != null) ringTimer.Stop(); } catch { }
            try { if (cursorTimer != null) cursorTimer.Stop(); } catch { }
            if (ringTarget != null)
            {
                try { ringTarget.HideRing(); } catch { }
                ringTarget = null;
            }
            ringActive = false;
            ringStopwatch = null;
            try
            {
                if (hook != IntPtr.Zero)
                {
                    Native.UnhookWindowsHookEx(hook);
                    hook = IntPtr.Zero;
                }
                if (mouseHook != IntPtr.Zero)
                {
                    Native.UnhookWindowsHookEx(mouseHook);
                    mouseHook = IntPtr.Zero;
                }
            }
            catch { }

            for (int i = 0; i < forms.Count; i++)
            {
                try { if (!forms[i].IsDisposed) forms[i].Hide(); } catch { }
            }

            try { Native.SetCursor(Cursors.Default.Handle); } catch { }
            Application.ExitThread();
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (exiting) return;
            if (e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.TaskManagerClosing) return;
            e.Cancel = true;
        }

        private void TopmostTimerTick(object sender, EventArgs e)
        {
            if (exiting) return;
            for (int i = 0; i < forms.Count; i++)
            {
                try
                {
                    OverlayForm form = forms[i];
                    if (!form.IsDisposed && form.IsHandleCreated)
                    {
                        Native.SetWindowPos(form.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                    }
                }
                catch { }
            }
        }

        private void CursorTimerTick(object sender, EventArgs e)
        {
            if (exiting) return;
            try
            {
                if (blankCursor != null) Native.SetCursor(blankCursor.Handle);
                else Native.SetCursor(IntPtr.Zero);
            }
            catch { }
        }

        private void AutoExitTimerTick(object sender, EventArgs e)
        {
            if (autoExitTimer != null) autoExitTimer.Stop();
            Exit();
        }

        private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                long message = wParam.ToInt64();
                if (message == Native.WM_KEYDOWN || message == Native.WM_SYSKEYDOWN)
                {
                    int vkCode = Marshal.ReadInt32(lParam);
                    if (vkCode == Native.VK_ESCAPE)
                    {
                        Program.Log("ESC_PRESSED");
                        Program.RequestExit();
                    }
                }
                return new IntPtr(1);
            }
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int message = wParam.ToInt32();
                if (message == Native.WM_RBUTTONDOWN) StartRing();
                else if (message == Native.WM_RBUTTONUP) EndRing();
                return new IntPtr(1);
            }
            return Native.CallNextHookEx(mouseHook, nCode, wParam, lParam);
        }

        private void StartRing()
        {
            if (exiting || ringActive) return;
            OverlayForm target = FindRingTarget();
            if (target == null) return;

            ringActive = true;
            ringTarget = target;
            ringStopwatch = Stopwatch.StartNew();
            target.ShowRing();

            if (ringTimer == null)
            {
                ringTimer = new WinTimer();
                ringTimer.Interval = 40;
                ringTimer.Tick += RingTimerTick;
            }
            ringTimer.Start();
            Program.Log("RIGHT_HOLD_START screen=" + target.ScreenInfo.DeviceName);
        }

        private void RingTimerTick(object sender, EventArgs e)
        {
            if (!ringActive) return;
            double elapsed = ringStopwatch != null ? ringStopwatch.Elapsed.TotalSeconds : 0.0;
            float progress = (float)Math.Min(1.0, elapsed / RingHoldSeconds);
            if (ringTarget != null) ringTarget.SetRingProgress(progress);
            if (progress >= 1f) CompleteRing();
        }

        private void EndRing()
        {
            if (!ringActive) return;
            double elapsed = ringStopwatch != null ? ringStopwatch.Elapsed.TotalSeconds : 0.0;
            if (elapsed >= RingHoldSeconds) CompleteRing();
            else CancelRing("released");
        }

        private void CancelRing(string reason)
        {
            if (!ringActive) return;
            ringActive = false;
            if (ringTimer != null) ringTimer.Stop();
            if (ringTarget != null) ringTarget.HideRing();
            Program.Log("RIGHT_HOLD_CANCEL " + reason);
            ringTarget = null;
            ringStopwatch = null;
        }

        private void CompleteRing()
        {
            if (!ringActive) return;
            ringActive = false;
            if (ringTimer != null) ringTimer.Stop();
            if (ringTarget != null) ringTarget.SetRingProgress(1f);
            Program.Log("RIGHT_HOLD_COMPLETE");
            RequestExit();
        }

        private OverlayForm FindRingTarget()
        {
            OverlayForm primary = null;
            Screen cursorScreen = null;
            try { cursorScreen = Screen.FromPoint(Cursor.Position); } catch { }

            for (int i = 0; i < forms.Count; i++)
            {
                OverlayForm form = forms[i];
                if (form.ScreenInfo.Primary) primary = form;
                if (cursorScreen != null && string.Equals(form.ScreenInfo.DeviceName, cursorScreen.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    return form;
                }
            }
            if (primary != null) return primary;
            return forms.Count > 0 ? forms[0] : null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { if (topmostTimer != null) topmostTimer.Dispose(); } catch { }
                try { if (autoExitTimer != null) autoExitTimer.Dispose(); } catch { }
                try { if (ringTimer != null) ringTimer.Dispose(); } catch { }
                try { if (cursorTimer != null) cursorTimer.Dispose(); } catch { }
                try
                {
                    if (hook != IntPtr.Zero)
                    {
                        Native.UnhookWindowsHookEx(hook);
                        hook = IntPtr.Zero;
                    }
                    if (mouseHook != IntPtr.Zero)
                    {
                        Native.UnhookWindowsHookEx(mouseHook);
                        mouseHook = IntPtr.Zero;
                    }
                }
                catch { }

                for (int i = 0; i < forms.Count; i++)
                {
                    try { forms[i].Dispose(); } catch { }
                }
                forms.Clear();

                if (blankCursor != null)
                {
                    try { blankCursor.Dispose(); } catch { }
                }
            }
            base.Dispose(disposing);
        }

        private static Cursor CreateBlankCursor()
        {
            try
            {
                const int size = 32;
                int stride = (size + 7) / 8;
                byte[] andMask = new byte[stride * size];
                byte[] xorMask = new byte[stride * size];
                for (int i = 0; i < andMask.Length; i++) andMask[i] = 0xFF;

                IntPtr handle = Native.CreateCursor(Native.GetModuleHandle(null), 0, 0, size, size, andMask, xorMask);
                if (handle != IntPtr.Zero) return new Cursor(handle);
                Program.Log("透明光标创建失败，使用备用光标。错误=" + Marshal.GetLastWin32Error());
            }
            catch (Exception ex)
            {
                Program.Log("透明光标创建异常: " + ex.Message);
            }

            try
            {
                using (Bitmap bitmap = new Bitmap(32, 32))
                {
                    IntPtr handle = bitmap.GetHicon();
                    return new Cursor(handle);
                }
            }
            catch
            {
                return null;
            }
        }
    }

    internal sealed class OverlayForm : Form
    {
        private readonly Screen screen;
        private readonly RingControl ring;

        internal OverlayForm(Screen screen, Cursor cursor)
        {
            this.screen = screen;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.Black;
            ForeColor = Color.Black;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = screen.Bounds;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            Text = "LightsOut";

            Cursor cursorToUse = cursor != null ? cursor : Cursors.Default;
            Cursor = cursorToUse;
            SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);

            ring = new RingControl();
            ring.Cursor = cursorToUse;
            ring.Visible = false;
            Controls.Add(ring);
        }

        internal Screen ScreenInfo
        {
            get { return screen; }
        }

        internal void ShowRing()
        {
            int diameter = (int)(Math.Min(ClientSize.Width, ClientSize.Height) * 0.20);
            if (diameter < 180) diameter = 180;
            if (diameter > 520) diameter = 520;
            ring.Bounds = new Rectangle((ClientSize.Width - diameter) / 2, (ClientSize.Height - diameter) / 2, diameter, diameter);
            ring.SetProgress(0f);
            ring.Visible = true;
            ring.BringToFront();
        }

        internal void SetRingProgress(float progress)
        {
            ring.SetProgress(progress);
        }

        internal void HideRing()
        {
            Rectangle bounds = ring.Bounds;
            ring.Visible = false;
            Invalidate(bounds);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.FillRectangle(Brushes.Black, e.ClipRectangle);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                Program.RequestExit();
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_SETCURSOR = 0x0020;
            if (m.Msg == WM_SETCURSOR)
            {
                if (Cursor != null && Cursor.Handle != Cursors.Default.Handle) Native.SetCursor(Cursor.Handle);
                else Native.SetCursor(IntPtr.Zero);
                m.Result = new IntPtr(1);
                return;
            }
            base.WndProc(ref m);
        }
    }

    internal sealed class RingControl : Control
    {
        private float progress;

        internal RingControl()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer, true);
            BackColor = Color.Black;
            TabStop = false;
        }

        internal void SetProgress(float value)
        {
            if (value < 0f) value = 0f;
            if (value > 1f) value = 1f;
            progress = value;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.Black);

            int size = Math.Min(ClientSize.Width, ClientSize.Height);
            int penWidth = Math.Max(6, size / 20);
            int inset = penWidth + 4;
            Rectangle ringBounds = new Rectangle(inset, inset, size - inset * 2, size - inset * 2);
            if (ringBounds.Width <= 0 || ringBounds.Height <= 0) return;

            using (Pen background = new Pen(Color.FromArgb(52, 55, 62), penWidth))
            using (Pen foreground = new Pen(Color.FromArgb(236, 239, 245), penWidth))
            {
                foreground.StartCap = LineCap.Round;
                foreground.EndCap = LineCap.Round;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.DrawEllipse(background, ringBounds);
                float sweep = 360f * progress;
                if (sweep > 0.5f)
                {
                    e.Graphics.DrawArc(foreground, ringBounds, -90f, sweep);
                }
            }
        }
    }

    internal static class Native
    {
        internal const int WH_KEYBOARD_LL = 13;
        internal const int WH_MOUSE_LL = 14;
        internal const int WM_KEYDOWN = 0x0100;
        internal const int WM_SYSKEYDOWN = 0x0104;
        internal const int WM_RBUTTONDOWN = 0x0204;
        internal const int WM_RBUTTONUP = 0x0205;
        internal const int VK_ESCAPE = 0x1B;

        internal const uint ES_CONTINUOUS = 0x80000000;
        internal const uint ES_SYSTEM_REQUIRED = 0x00000001;
        internal const uint ES_DISPLAY_REQUIRED = 0x00000002;

        internal const uint SWP_NOSIZE = 0x0001;
        internal const uint SWP_NOMOVE = 0x0002;
        internal const uint SWP_NOACTIVATE = 0x0010;
        internal const uint SWP_SHOWWINDOW = 0x0040;
        internal static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        internal delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        internal static extern bool SetProcessDPIAware();

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        internal static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        internal static extern IntPtr SetCursor(IntPtr hCursor);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr CreateCursor(IntPtr hInst, int xHotSpot, int yHotSpot, int nWidth, int nHeight, byte[] pvANDPlane, byte[] pvXORPlane);

        [DllImport("kernel32.dll")]
        internal static extern uint SetThreadExecutionState(uint esFlags);
    }
}
