// PBZPlayerWPF.cs — CustomBGM v0.6.2 常驻播放进程（WPF MediaElement = Windows Media Foundation 解码）
// v0.6.1（11-04 夜）：
//   - 修切曲无声：交叉淡出结束后未重新武装淡入，新曲以 fadeLevel=0 永久静音（死亡曲/试播按此路径全哑）；
//     现在淡出完成后按是否仍持有 Source 重新武装淡入或复位音量
//   - alive.txt 改由专用线程写（System.Threading.Timer 无引用会被 GC 回收停摆）
//   - 新增看门狗：DispatcherTimer（Background 优先级）>15s 无 tick → 记日志 + 自杀退出，
//     Lua 哨兵 ≤5s 内重新拉起（21:49 实测 UI 泵停滞无声卡死的兜底自救）
// v0.6.2（11-04 深夜）：
//   - alive.txt 改写 unix epoch 秒：原先写 .NET Ticks（纪元公元1年），Lua os.time() 相减恒为负，
//     playerAlive() 永远判活 → 播放器死了永不重建、F7 谎报"运行中"（22:59 会话实证）
// v0.6.7（11-18）：
//   - 支持 state.txt 的 reload=1 行：重读 player.ini（此前"重载音乐配置"按钮只刷 Lua 侧显示，
//     播放器启动后从不重读 ini，换歌必须重启进程——11-18 白天班实锤修复）
// v0.6.8（11-29，响应 Nexus #1194 评论"smart shuffle / better playlist detection"）：
//   - 智能随机：洗牌袋轮换（一个周期内每首放一遍，不连播同曲）；旧代码每次 new Random(DateTime.Now.Ticks)
//     → 同一毫秒量级的触发会拿到相同种子抽出同一首，且完全无"不重复"记忆
//   - 歌单池循环不再原地重播同一首：一首放完自动抽下一首（单文件仍是原地循环）
//   - 递归扫描子文件夹（[playlist] recursive，默认 1；0=只扫该层）+ 20 秒扫描缓存 + 2 万首上限保护
// 支持：mp3 / wav / wma / m4a / aac / flac（ogg 不支持）
// 新增（相对 v0.5）：
//   - 每类曲目独立音量（[volumes] combat/low/death，0~100）+ 全局音量（global，可被菜单实时改）
//   - 切曲淡入淡出（0.4s），死亡曲播完自然结束，复cue/脱战淡出
//   - 歌单池：player.ini 里填【文件夹路径】即从该文件夹随机抽曲（mp3/wav/flac/wma/m4a/aac）
//   - state.txt 支持 volume=0~100 行：菜单实时改全局音量
//   - volume_override.txt：菜单"保存音量"写盘，启动时优先于 global
// 协议不变：state.txt + heartbeat.txt + alive.txt + player.log；单实例互斥体
//   - heartbeat 5 秒失效 → 停声待命
//   - state: combat(循环) / low(循环) / death(播一次) / explore / stop / off(停)
//   - /selftest；/warmup
// 编译：csc -target:winexe -r:System.dll -r:System.Core.dll -r:WindowsBase.dll
//        -r:PresentationCore.dll -r:PresentationFramework.dll -r:System.Xaml.dll PBZPlayerWPF.cs
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace PBZCustomBGM
{
    internal static class PBZPlayerWPF
    {
        const string MutexName = "PBZCustomBGM.Player.Mutex";
        const string StateFile = "state.txt";
        const string HeartbeatFile = "heartbeat.txt";
        const string AliveFile = "alive.txt";
        const string LogFile = "player.log";
        const string IniFile = "player.ini";
        const string VolOverrideFile = "volume_override.txt";
        const int SR = 22050;

        static string baseDir;
        static string combatPath = "combat.wav";
        static string lowPath = "low.wav";
        static string deathPath = "death.wav";
        static string bossPath;                                      // 决战曲：null = 沿用低血曲歌源
        static double volCombat = 0.8, volLow = 0.9, volDeath = 1.0; // 每类 0~1
        static double volBoss = 0.9;
        static int globalVol = 100;                                  // 全局 0~100

        static MediaElement media;
        static string lastState;
        static string lastPreview;
        static string lastOpen;             // 上一次处理的 open= 目标（null=无）
        static bool lastReload;             // reload=1 行的上升沿检测（true→false 之间只触发一次重读）
        static bool loopMode, onceMode, previewMode;
        static string currentLoopFile;      // 当前循环的文件（池子里已选定的那首）
        static bool currentLoopIsPool;      // 当前循环来自歌单池 → 一首放完自动换下一首
        static string currentPoolSource;    // 当前循环的来源配置（文件夹路径），换曲时重新抽

        // v0.6.8 模式切换（F7 面板「模式」按钮）：
        //   file = 原方式：走 [files] 里的单文件（默认，老配置零影响）
        //   pool = 评论方式：走 [playlist] 里的文件夹池；某个触发在 [playlist] 没配就回落 [files]
        // 两种配置各存一份，切换只动 Mode 一个键，不丢任何人的配置。
        static string playlistMode = "file";                                  // "file" | "pool"
        static readonly System.Collections.Generic.Dictionary<string, string> poolPaths
            = new System.Collections.Generic.Dictionary<string, string>();    // [playlist] low/combat/death/boss

        // v0.6.8 歌单池：洗牌袋 + 扫描缓存
        // 旧实现每次抽曲都 new Random(DateTime.Now.Ticks)：短时间内的多次调用会拿到同一个种子
        // → 抽出同一首（实测 40 次抽 5 首出现成串重复）；而且没有任何"不重复"记忆。
        static readonly Random rnd = new Random();               // 单实例复用，别每次 new
        static readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>> poolCache
            = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>>();
        static readonly System.Collections.Generic.Dictionary<string, DateTime> poolCacheAt
            = new System.Collections.Generic.Dictionary<string, DateTime>();
        static readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>> bags
            = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>>();
        const double PoolCacheSeconds = 20.0;   // 池子内容缓存：避免每次触发都重扫大目录
        const int PoolMaxFiles = 20000;         // 安全上限：超大目录不至于把触发卡住
        static bool playlistRecursive = true;   // [playlist] recursive：是否扫描子文件夹（v0.6.8 默认开）

        // 淡入淡出状态机（100ms/步 ×4 ≈ 0.4s）
        static int fadeDir = 0;          // -1 淡出, +1 淡入, 0 无
        static double fadeLevel = 1.0;   // 0~1 乘子
        static Action pendingAfterFade;

        // 看门狗：Tick 每 100ms 戳一次；独立守护线程读戳判断 UI 泵死活
        static long lastUiTick;
        static Thread housekeeping;

        static int Main(string[] args)
        {
            baseDir = AppDomain.CurrentDomain.BaseDirectory;
            bool created = false;
            var mutex = new Mutex(true, MutexName, out created);
            if (!created) return 0;
            try
            {
                if (args != null && args.Length > 0)
                {
                    var a0 = args[0].TrimStart('/', '-');
                    if (string.Equals(a0, "selftest", StringComparison.OrdinalIgnoreCase)) { SelfTest(); return 0; }
                    if (string.Equals(a0, "warmup", StringComparison.OrdinalIgnoreCase)) { Warmup(); return 0; }
                }
                var th = new Thread(new ThreadStart(HostThread));
                th.SetApartmentState(ApartmentState.STA);
                th.IsBackground = false;
                th.Start();
                th.Join();
            }
            catch (Exception e)
            {
                try { Log("fatal: " + e.Message); } catch { }
            }
            finally
            {
                try { if (media != null) { media.Stop(); media.Source = null; } } catch { }
                try { mutex.ReleaseMutex(); } catch { }
            }
            return 0;
        }

        // ---------------- 焦点防护 ----------------
        // 隐藏窗口若成为前台焦点，游戏会失焦 → UE 引擎停用全部输入（手柄 A 无反应）。
        // WS_EX_NOACTIVATE 从系统层面禁止本窗口成为前台：无论进程重启多少次都不可能再抢焦点。
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        const int GWL_EXSTYLE = -20;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_TOOLWINDOW = 0x00000080;

        static void ApplyNoActivateStyle(Window window)
        {
            try
            {
                var wih = new System.Windows.Interop.WindowInteropHelper(window);
                if (wih.Handle == IntPtr.Zero) return;
                int ex = GetWindowLong(wih.Handle, GWL_EXSTYLE);
                SetWindowLong(wih.Handle, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
                Log("focus-guard: WS_EX_NOACTIVATE applied (window can never take foreground)");
            }
            catch (Exception e) { try { Log("focus-guard error: " + e.Message); } catch { } }
        }

        // ---------------- STA 宿主 ----------------

        static void HostThread()
        {
            // 标准 WPF 上下文：没有 Application 时 MediaElement 音频管线会静默失效（v0.2 教训）
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            LoadIni();
            Log("started (MediaElement v0.6.8+focus-guard), baseDir=" + baseDir);

            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                Width = 200, Height = 120,
                Left = -2200, Top = -2000,
                Opacity = 0,
                Title = "PBZMusicPlayer",
            };
            var grid = new Grid();
            media = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Manual,
                ScrubbingEnabled = false,
            };
            grid.Children.Add(media);
            window.Content = grid;

            media.MediaEnded += delegate { OnMediaEnded(); };
            media.MediaFailed += delegate(object s, System.Windows.ExceptionRoutedEventArgs e)
            {
                Log("media failed: " + e.ErrorException.Message);
            };
            media.MediaOpened += delegate
            {
                ApplyMediaVolume();
                Log("media opened (vol=" + Math.Round(TypeVolOf(activeType) * (globalVol / 100.0) * 100.0)
                    + "%, fadeDir=" + fadeDir + ")");
            };

            // 独立守护线程：写 alive.txt + 看门狗。
            // 不能用匿名 System.Threading.Timer（无托管引用会被 GC 回收，心跳无声停摆）；
            // 也不能只依赖 DispatcherTimer（Background 优先级可被饿死——21:49 实测 UI 泵停滞无声卡死）。
            housekeeping = new Thread(delegate()
            {
                while (true)
                {
                    Thread.Sleep(1000);
                    // 写 unix epoch 秒：Lua 侧 playerAlive() 用 os.time() 比对。
                    // 曾误写 .NET Ticks（纪元=公元1年，比 unix 大 ~638 年）→ 差值恒为负 → Lua 永远判"活着"，自愈失效（11-04 踩）。
                    long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                    try { File.WriteAllText(baseDir + AliveFile, now.ToString()); } catch { }
                    long ui = Interlocked.Read(ref lastUiTick);
                    if (ui != 0 && DateTime.UtcNow.Ticks - ui > TimeSpan.TicksPerSecond * 15)
                    {
                        try { Log("watchdog: ui pump stalled >15s, auto-exit for revive"); } catch { }
                        try { Environment.Exit(2); } catch { }
                    }
                }
            });
            housekeeping.IsBackground = false;
            housekeeping.Start();

            var timer = new DispatcherTimer(DispatcherPriority.Background);
            timer.Interval = TimeSpan.FromMilliseconds(100);
            timer.Tick += delegate { Tick(); };
            timer.Start();
            window.Show();
            ApplyNoActivateStyle(window);

            try { app.Run(); }
            catch (Exception e) { try { Log("app ended: " + e.Message); } catch { } }
        }

        // ---------------- 音量与淡入淡出 ----------------

        static string activeType = "low";
        static double TypeVolOf(string key)
        {
            if (key == "combat") return volCombat;
            if (key == "death") return volDeath;
            if (key == "boss") return volBoss;
            return volLow;
        }

        static void ApplyMediaVolume()
        {
            try
            {
                double v = TypeVolOf(activeType) * (globalVol / 100.0) * fadeLevel;
                if (v < 0) v = 0; if (v > 1) v = 1;
                media.Volume = v;
            }
            catch { }
        }

        static void FadeStep()
        {
            if (fadeDir == 0) return;
            if (fadeDir < 0)
            {
                fadeLevel -= 0.25;
                if (fadeLevel <= 0)
                {
                    fadeLevel = 0;
                    fadeDir = 0;
                    var p = pendingAfterFade;
                    pendingAfterFade = null;
                    if (p != null) p();

                    // v0.6.1 修复：切曲淡出收尾后必须重新武装淡入。
                    // 旧代码到此直接 return，fadeLevel 悬在 0、fadeDir=0，
                    // 新曲 MediaOpened 后 ApplyMediaVolume 算出 音量×0=0 且无人再动它 → 永久静声。
                    // 淡出挂的是"切曲"且新 Source 已就位 → 从 0 淡入；挂的是"停"（Source 已清） → 音量复位待命。
                    if (media != null && media.Source != null) { fadeLevel = 0; fadeDir = +1; }
                    else { fadeLevel = 1.0; fadeDir = 0; }
                    return;
                }
                try { media.Volume = TypeVolOf(activeType) * (globalVol / 100.0) * fadeLevel; } catch { }
            }
            else
            {
                fadeLevel += 0.25;
                if (fadeLevel >= 1) { fadeLevel = 1; fadeDir = 0; }
                try { media.Volume = TypeVolOf(activeType) * (globalVol / 100.0) * fadeLevel; } catch { }
            }
        }

        static void HardStop()
        {
            try { if (media != null && media.Source != null) { media.Stop(); media.Source = null; } } catch { }
            loopMode = false; onceMode = false; previewMode = false;
            currentLoopFile = null;
            currentLoopIsPool = false;
            currentPoolSource = null;
            fadeDir = 0; fadeLevel = 1.0; pendingAfterFade = null;
        }

        // ---------------- 主循环 ----------------

        static void Tick()
        {
            lastUiTick = DateTime.UtcNow.Ticks; // 看门狗用：证明 UI 泵还活着
            try
            {
                FadeStep();

                string state, preview, openPath; bool reload;
                ParseStateFile(out state, out preview, out openPath, out reload);
                // reload=1（F7"重载音乐配置"）：上升沿触发一次 ini 重读，
                // 新曲目路径对下一次状态切换生效（不打断正在播的曲子）
                if (reload && !lastReload)
                {
                    Log("reload: re-reading player.ini");
                    LoadIni();
                }
                lastReload = reload;
                if (!IsHeartbeatFresh(5.0) || state == null)
                {
                    if (lastState != null && media != null && media.Source != null)
                    {
                        HardStop();
                        Log("heartbeat lost -> stopped");
                    }
                    lastState = null; lastPreview = null; lastOpen = null;
                    return;
                }
                if (!string.Equals(state, lastState, StringComparison.OrdinalIgnoreCase))
                {
                    lastState = state;
                    lastPreview = null;
                    ApplyState(state);
                }
                else if (preview != lastPreview)
                {
                    lastPreview = preview;
                    if (!string.IsNullOrEmpty(preview)) StartPreview(preview);
                }
                // open= 目录：与 preview 同机制，内容变化即执行（Lua 侧 force 写盘 + 4s 保护窗）
                if (openPath != lastOpen)
                {
                    lastOpen = openPath;
                    if (!string.IsNullOrEmpty(openPath)) OpenFolder(openPath);
                }
            }
            catch (Exception e) { try { Log("tick error: " + e.Message); } catch { } }
        }

        static void ApplyState(string s)
        {
            if (s == "combat") PlayType(ResolveForMode("combat", combatPath), "combat", false);
            else if (s == "low") PlayType(ResolveForMode("low", lowPath), "low", false);
            else if (s == "death") PlayType(ResolveForMode("death", deathPath), "death", true);
            else if (s == "boss")
            {
                // 决战曲留空 = 沿用低血曲：两种模式各自回落，不能把 file/pool 混起来
                string bossVal = string.IsNullOrEmpty(bossPath) ? lowPath : bossPath;
                if (playlistMode == "pool")
                {
                    string poolBoss;
                    if (poolPaths.TryGetValue("boss", out poolBoss) && !string.IsNullOrEmpty(poolBoss))
                        bossVal = poolBoss;
                    else
                        bossVal = ResolveForMode("low", lowPath); // 池子没配 boss → 用低血曲当前模式的歌源
                }
                PlayType(bossVal, "boss", false);
            }
            else
            {
                // explore / stop / off：淡出后停
                currentLoopIsPool = false;
                currentPoolSource = null;
                if (media != null && media.Source != null)
                {
                    pendingAfterFade = delegate { HardStop(); };
                    fadeDir = -1;
                }
                else HardStop();
            }
        }

        // 按配置项起播：区分「指向单个文件」和「指向歌单池文件夹」，
        // 池子要记住来源，循环时一首放完才好接着抽下一首（v0.6.8）。
        static void PlayType(string cfgPath, string key, bool once)
        {
            string resolved = Resolve(cfgPath);
            bool isPool = false;
            try { isPool = !string.IsNullOrEmpty(resolved) && Directory.Exists(resolved); } catch { }
            SwitchMedia(PickMedia(cfgPath), key, once);
            currentPoolSource = isPool ? resolved : null;
            currentLoopIsPool = isPool && !once;
        }

        // v0.6.8 模式生效入口：返回该触发在当前模式下真正要用的配置值。
        //   Mode = file → 用 [files]（老方式）
        //   Mode = pool → 优先用 [playlist]，该触发在 [playlist] 留空则回落 [files]
        // 这样「只让战斗用池子、其他保持单文件」这种混合用法也成立。
        static string ResolveForMode(string key, string fileVal)
        {
            if (playlistMode != "pool") return fileVal;
            string poolVal;
            if (poolPaths.TryGetValue(key, out poolVal) && !string.IsNullOrEmpty(poolVal)) return poolVal;
            return fileVal; // 池子没配 → 回落原方式，不会变成静音
        }

        static void SwitchMedia(string file, string key, bool once)
        {
            try
            {
                if (string.IsNullOrEmpty(file))
                {
                    if (currentLoopFile != key) Log("media missing for " + key);
                    if (media != null && media.Source != null)
                    {
                        pendingAfterFade = delegate { HardStop(); };
                        fadeDir = -1;
                    }
                    else HardStop();
                    currentLoopFile = key;
                    return;
                }
                activeType = key;
                bool wasActive = media != null && media.Source != null;
                Action open = delegate
                {
                    DoOpen(file, once);
                };
                if (wasActive)
                {
                    pendingAfterFade = open;
                    fadeDir = -1;
                }
                else
                {
                    fadeLevel = 0; fadeDir = +1;
                    open();
                }
            }
            catch (Exception e) { Log("SwitchMedia error: " + e.Message); }
        }

        static void DoOpen(string file, bool once)
        {
            try
            {
                if (media == null) return;
                if (media.Source != null) { media.Stop(); media.Source = null; }
                loopMode = !once; onceMode = once; previewMode = false;
                currentLoopFile = once ? null : file;
                media.Source = new Uri(file, UriKind.Absolute);
                media.Volume = 0;
                media.Play();
                Log((once ? "once " : "loop ") + "[" + activeType + " v" + Math.Round(TypeVolOf(activeType) * (globalVol / 100.0) * 100) + "%]: " + file);
            }
            catch (Exception e) { Log("DoOpen error: " + e.Message); }
        }
        static void StartPreview(string file)
        {
            try
            {
                string f = PickMedia(file);
                if (string.IsNullOrEmpty(f)) { Log("preview missing: " + file); return; }
                activeType = "preview";
                bool wasActive = media != null && media.Source != null;
                Action open = delegate
                {
                    if (media.Source != null) { media.Stop(); media.Source = null; }
                    loopMode = false; onceMode = false; previewMode = true;
                    currentLoopFile = null;
                    currentLoopIsPool = false;
                    currentPoolSource = null;
                    media.Source = new Uri(f, UriKind.Absolute);
                    media.Volume = 0;
                    media.Play();
                    Log("preview: " + f);
                };
                if (wasActive) { pendingAfterFade = open; fadeDir = -1; }
                else { fadeLevel = 0; fadeDir = +1; open(); }
            }
            catch (Exception e) { Log("StartPreview error: " + e.Message); }
        }

        static void OnMediaEnded()
        {
            try
            {
                if (previewMode)
                {
                    Log("preview finished");
                    ApplyState(lastState);
                    return;
                }
                if (loopMode)
                {
                    // v0.6.8：歌单池循环 → 一首放完抽下一首（洗牌袋保证一个周期内不重复），
                    // 单文件配置仍走原地重播（老行为不变）。
                    if (currentLoopIsPool)
                    {
                        string next = PickMedia(currentPoolSource);
                        if (!string.IsNullOrEmpty(next))
                        {
                            DoOpen(next, false);
                            currentLoopIsPool = true;
                            return;
                        }
                        // 池子读不到了（目录被删/移走）→ 退回原地循环，别变成静音
                        Log("pool gone, fallback to in-place loop: " + currentPoolSource);
                    }
                    media.Position = TimeSpan.Zero;
                    media.Play();
                    return;
                }
                // once（死亡曲）自然结束 → 保持安静
            }
            catch (Exception e) { Log("OnMediaEnded error: " + e.Message); }
        }

        // ---------------- 曲目解析（文件 or 歌单池文件夹） ----------------

        static readonly string[] MediaExts = { "*.mp3", "*.wav", "*.flac", "*.wma", "*.m4a", "*.aac" };

        // 解析一个配置项：文件 → 原样返回；文件夹 → 从池子里"智能随机"抽一首（v0.6.8）
        static string PickMedia(string p)
        {
            if (string.IsNullOrEmpty(p)) return null;
            string f = Resolve(p);
            try
            {
                if (Directory.Exists(f)) return PickFromPool(f);
                if (File.Exists(f)) return f;
            }
            catch { }
            return null;
        }

        // 歌单池：扫描（带缓存 + 递归）→ 洗牌袋抽签
        static string PickFromPool(string dir)
        {
            var list = GetPoolFiles(dir);
            if (list == null || list.Count == 0) return null;
            return DrawFromBag(dir, list);
        }

        // 洗牌袋（shuffle bag）：把池子里的曲目打乱成一袋，一张张抽；
        // 抽空再重新洗一袋。保证「一个周期内每首各放一遍、不连播同曲」，
        // 这正是评论里要的 smart shuffle，比"随机取一首"体感好得多。
        static string DrawFromBag(string dir, System.Collections.Generic.List<string> list)
        {
            System.Collections.Generic.List<string> bag;
            if (!bags.TryGetValue(dir, out bag) || bag == null || bag.Count == 0)
            {
                bag = new System.Collections.Generic.List<string>(list);
                Shuffle(bag);
                // 上一袋的最后一首如果是这袋的第一首 → 交换一下，避免跨袋连播同一首
                if (bag.Count > 1 && currentLoopIsPool && !string.IsNullOrEmpty(currentLoopFile)
                    && string.Equals(bag[bag.Count - 1], currentLoopFile, StringComparison.OrdinalIgnoreCase))
                {
                    string tmp = bag[bag.Count - 1];
                    bag[bag.Count - 1] = bag[0];
                    bag[0] = tmp;
                }
                bags[dir] = bag;
            }
            string pick = bag[bag.Count - 1];
            bag.RemoveAt(bag.Count - 1);
            return pick;
        }

        static void Shuffle(System.Collections.Generic.List<string> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rnd.Next(i + 1);
                string t = list[i]; list[i] = list[j]; list[j] = t;
            }
        }

        // 扫描池子（20 秒缓存；[playlist] recursive=1 时含子文件夹）
        static System.Collections.Generic.List<string> GetPoolFiles(string dir)
        {
            System.Collections.Generic.List<string> cached;
            DateTime at;
            if (poolCache.TryGetValue(dir, out cached) && poolCacheAt.TryGetValue(dir, out at)
                && (DateTime.UtcNow - at).TotalSeconds < PoolCacheSeconds)
                return cached;

            var list = new System.Collections.Generic.List<string>();
            try
            {
                // v0.6.8：是否递归子文件夹（旧版只扫一层，歌按文件夹分类的用户会漏歌）
                var opt = playlistRecursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (var pat in MediaExts)
                {
                    try { list.AddRange(Directory.GetFiles(dir, pat, opt)); }
                    catch { }
                    if (list.Count >= PoolMaxFiles) break;
                }
                // 去重（理论上不会重，但递归 + 多个 pattern 出意外时兜一下）
                if (list.Count > 1)
                {
                    var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var uniq = new System.Collections.Generic.List<string>(list.Count);
                    foreach (var s in list) if (seen.Add(s)) uniq.Add(s);
                    list = uniq;
                }
                if (list.Count > PoolMaxFiles)
                {
                    list.RemoveRange(PoolMaxFiles, list.Count - PoolMaxFiles);
                    Log("pool too large, capped at " + PoolMaxFiles + ": " + dir);
                }
                if (list.Count == 0) Log("pool empty: " + dir);
                else Log("pool scan (" + (playlistRecursive ? "recursive" : "top-level") + "): " + list.Count + " track(s) in " + dir);
            }
            catch (Exception e) { Log("pool scan error: " + e.Message); }

            poolCache[dir] = list;
            poolCacheAt[dir] = DateTime.UtcNow;
            // 只有池子内容【真的变了】才让洗牌袋作废。
            // 早期写法是无条件 bags.Remove(dir)：20 秒缓存一过期就重洗，
            // 长战斗里会把"每首各放一遍"的保证切碎（袋子刚抽一半就被重置）。
            System.Collections.Generic.List<string> prevBag;
            if (!bags.TryGetValue(dir, out prevBag) || prevBag == null)
            {
                // 没有袋子（首次 / 已被抽空）→ 无需作废，下次抽签自然重洗
            }
            else
            {
                // 把当前袋子里剩下的曲目与最新扫描结果比对：出现新曲目才重洗
                bool changed = false;
                foreach (var f in list)
                {
                    if (!prevBag.Contains(f)) { changed = true; break; }
                }
                if (changed) bags.Remove(dir);
            }
            return list;
        }

        // ---------------- 系统文件 ----------------

        static bool IsHeartbeatFresh(double maxAgeSeconds)
        {
            try
            {
                var f = baseDir + HeartbeatFile;
                if (!File.Exists(f)) return false;
                var age = (DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalSeconds;
                return age >= -2.0 && age <= maxAgeSeconds;
            }
            catch { return false; }
        }

        static void ParseStateFile(out string state, out string preview, out string openPath, out bool reload)
        {
            state = null; preview = null; openPath = null; reload = false;
            try
            {
                if (!File.Exists(baseDir + StateFile)) return;
                foreach (var raw in File.ReadAllLines(baseDir + StateFile))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    var v = line.Substring(eq + 1).Trim().Replace("\"", "");
                    if (k == "state" && v.Length > 0) state = v;
                    else if (k == "preview" && v.Length > 0) preview = v;
                    else if (k == "open" && v.Length > 0) openPath = v;
                    else if (k == "volume")
                    {
                        int d;
                        if (int.TryParse(v, out d) && d >= 0 && d <= 100 && d != globalVol)
                        {
                            globalVol = d;
                            ApplyMediaVolume();
                            Log("global volume -> " + d + "%");
                        }
                    }
                    else if (k == "reload")
                    {
                        reload = (v == "1");
                    }
                }
            }
            catch { }
        }

        // 用 ShellExecute 打开目录（资源管理器）：F7"打开音乐文件夹"由此代劳，
        // 游戏线程里的 LaunchURL(file:///目录) 实测会卡死游戏（11-05 踩），故移到本进程执行
        static void OpenFolder(string path)
        {
            try
            {
                Log("open folder: " + path);
                var psi = new System.Diagnostics.ProcessStartInfo();
                psi.FileName = path;
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception e)
            {
                try { Log("open folder error: " + e.Message); } catch { }
            }
        }

        static void LoadIni()
        {
            try
            {
                var f = baseDir + IniFile;
                // 默认值
                combatPath = "combat.wav"; lowPath = "low.wav"; deathPath = "death.wav"; bossPath = null;
                volCombat = 0.8; volLow = 0.9; volDeath = 1.0; volBoss = 0.9; globalVol = 100;
                playlistRecursive = true;
                playlistMode = "file";       // 默认原方式：老配置零影响
                poolPaths.Clear();
                if (!File.Exists(f)) { Log(IniFile + " not found, using defaults"); return; }
                string section = "";
                foreach (var raw in File.ReadAllLines(f))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    if (line.StartsWith("["))
                    {
                        section = line.Trim('[', ']').ToLowerInvariant();
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    var v = line.Substring(eq + 1).Trim().Replace("\"", "");
                    double d;
                    if (section == "files")
                    {
                        if (k == "combat") combatPath = v;
                        else if (k == "low") lowPath = v;
                        else if (k == "death") deathPath = v;
                        else if (k == "boss") bossPath = v;
                    }
                    else if (section == "playlist")
                    {
                        // v0.6.8：歌单池配置 + 模式开关
                        //   Mode     = file | pool  （F7「模式」按钮写回本键）
                        //   low/combat/death/boss = 文件夹路径（留空 = 该触发回落 [files]）
                        //   recursive = 1/0 是否扫子文件夹
                        if (k == "mode")
                        {
                            playlistMode = (v.ToLowerInvariant() == "pool") ? "pool" : "file";
                        }
                        else if (k == "recursive")
                        {
                            playlistRecursive = (v != "0");
                        }
                        else
                        {
                            poolPaths[k] = v;
                        }
                    }
                    else if (section == "volumes")
                    {
                        if (double.TryParse(v, out d))
                        {
                            if (d < 0) d = 0; if (d > 100) d = 100;
                            if (k == "combat") volCombat = d / 100.0;
                            else if (k == "low") volLow = d / 100.0;
                            else if (k == "death") volDeath = d / 100.0;
                            else if (k == "boss") volBoss = d / 100.0;
                            else if (k == "global") globalVol = (int)d;
                        }
                    }
                }
                // 菜单"保存音量"的覆盖文件优先
                var vo = baseDir + VolOverrideFile;
                if (File.Exists(vo))
                {
                    int d;
                    if (int.TryParse(File.ReadAllText(vo).Trim(), out d) && d >= 0 && d <= 100) globalVol = d;
                }
                Log(string.Format("files: combat={0} low={1} death={2} boss={3} | vol c/l/d/b/g={4}/{5}/{6}/{7}/{8}% | mode={9} playlist recursive={10}",
                    combatPath, lowPath, deathPath, bossPath,
                    (int)Math.Round(volCombat * 100), (int)Math.Round(volLow * 100),
                    (int)Math.Round(volDeath * 100), (int)Math.Round(volBoss * 100), globalVol,
                    playlistMode, playlistRecursive ? 1 : 0));
            }
            catch (Exception e) { Log("LoadIni error: " + e.Message); }
        }

        static void Log(string s)
        {
            try
            {
                var path = baseDir + LogFile;
                var line = DateTime.Now.ToString("HH:mm:ss") + "  " + s + Environment.NewLine;
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.WriteAllText(path, "");
                File.AppendAllText(path, line);
            }
            catch { }
        }

        // ---------------- 自检 与 测试音 ----------------

        static void SelfTest()
        {
            try
            {
                LoadIni();
                var ok = new System.Text.StringBuilder();
                ok.AppendLine("selftest=true");
                ok.AppendLine("build=mediaelement-v0.6");
                ok.AppendLine("time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                ok.AppendLine("combat=" + Resolve(combatPath) + " exists=" + (File.Exists(Resolve(combatPath)) || Directory.Exists(Resolve(combatPath)) ? "1" : "0"));
                ok.AppendLine("low=" + Resolve(lowPath) + " exists=" + (File.Exists(Resolve(lowPath)) || Directory.Exists(Resolve(lowPath)) ? "1" : "0"));
                ok.AppendLine("death=" + Resolve(deathPath) + " exists=" + (File.Exists(Resolve(deathPath)) || Directory.Exists(Resolve(deathPath)) ? "1" : "0"));
                ok.AppendLine(string.Format("volumes c/l/d/g = {0}/{1}/{2}/{3}",
                    (int)Math.Round(volCombat * 100), (int)Math.Round(volLow * 100),
                    (int)Math.Round(volDeath * 100), globalVol));
                File.WriteAllText(baseDir + "selftest_ok.txt", ok.ToString());
            }
            catch (Exception e)
            {
                try { File.WriteAllText(baseDir + "selftest_ok.txt", "selftest=false\r\nerror=" + e.Message); } catch { }
            }
        }

        static void Warmup()
        {
            try
            {
                WriteWav(Resolve(combatPath), delegate(int i)
                {
                    double t = (i % (1.5 * SR)) / (double)SR;
                    double f = (t < 0.75) ? 440.0 : 660.0;
                    double edge = Math.Min(t, 1.5 - t) / 0.06; if (edge > 1.0) edge = 1.0;
                    return Math.Sin(2 * Math.PI * f * t) * 0.45 * edge;
                }, 6);
                WriteWav(Resolve(lowPath), delegate(int i)
                {
                    double t = (i % (0.5 * SR)) / (double)SR;
                    double on = (t > 0.02 && t < 0.14) ? 1.0 : 0.0;
                    double env = Math.Min(t - 0.02, 0.14 - t) / 0.02; if (env > 1.0) env = 1.0;
                    return Math.Sin(2 * Math.PI * 880.0 * t) * 0.35 * on * env;
                }, 5);
                WriteWav(Resolve(deathPath), delegate(int i)
                {
                    double t = (double)i / (double)SR;
                    double f = 300.0 - 50.0 * t;
                    double env = Math.Max(0.0, 1.0 - t / 3.0);
                    return Math.Sin(2 * Math.PI * f * t) * 0.4 * env;
                }, 3);
                Log("warmup done");
            }
            catch (Exception e)
            {
                try { Log("warmup error: " + e.Message); } catch { }
            }
        }

        static short ToShort(double s)
        {
            if (s > 1.0) s = 1.0; if (s < -1.0) s = -1.0;
            return (short)(s * 32767.0);
        }

        static string Resolve(string p)
        {
            if (string.IsNullOrEmpty(p)) return null;
            if (!Path.IsPathRooted(p)) p = Path.Combine(baseDir, p);
            return p;
        }

        static void WriteWav(string path, Func<int, double> fn, int seconds)
        {
            using (var fs = new FileStream(path, FileMode.Create))
            using (var w = new System.IO.BinaryWriter(fs))
            {
                int dataBytes = seconds * SR * 2;
                w.Write(new byte[] { 0x52, 0x49, 0x46, 0x46 });
                w.Write(36 + dataBytes);
                w.Write(new byte[] { 0x57, 0x41, 0x56, 0x45 });
                w.Write(new byte[] { 0x66, 0x6D, 0x74, 0x20 });
                w.Write(16); w.Write((short)1); w.Write((short)1);
                w.Write(SR); w.Write(SR * 2); w.Write((short)2); w.Write((short)16);
                w.Write(new byte[] { 0x64, 0x61, 0x74, 0x61 });
                w.Write(dataBytes);
                for (int i = 0; i < seconds * SR; i++) w.Write(ToShort(fn(i)));
            }
        }
    }
}
