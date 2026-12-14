using System;                                       
using System.Collections.Generic;                       
using System.Collections.Frozen;
using System.IO;
using System.Linq;
// ▼▼▼ GetCustomAttributes<T> ▼▼▼
using System.Reflection;
// ▲▲▲ ▲▲▲ ▲▲▲
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Core.Attributes.Registration; 
using CounterStrikeSharp.API.Modules.Events;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Timers;
// ▼▼▼ 新增：攔截底層記憶體必須引入的命名空間 ▼▼▼
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
// ▲▲▲ ▲▲▲ ▲▲▲

namespace MatchZy
{
    [MinimumApiVersion(227)]
    public partial class MatchZy : BasePlugin
    {
        
        public override string ModuleName => "MatchZy";

        public override string ModuleVersion => "0.9.0";

        public override string ModuleAuthor => "WD- (https://github.com/shobhit-pathak/)";

        public override string ModuleDescription => "A plugin for running and managing CS2 practice/pugs/scrims/matches!";
        public CounterStrikeSharp.API.Modules.Timers.Timer? matchStartCountdownTimer = null;
        public int countdownRemaining = 7;

        public string chatPrefix = $"[{ChatColors.Green}MatchZy{ChatColors.Default}]";
        public string adminChatPrefix = $"[{ChatColors.Red}ADMIN{ChatColors.Default}]";

        // Plugin start phase data
        public bool isPractice = false;
        public bool isSleep = false;
        public bool readyAvailable = false;
        public bool matchStarted = false;
        public bool isWarmup = false;
        public bool isCountdownActive = false; 
        public bool isShufflePending = false; 
        public bool isAutoResetTimerActive = false;
        public bool isKnifeRound = false;
        public bool isSideSelectionPhase = false;
        public bool isMatchLive = false;
        public long liveMatchId = -1;
        public int autoStartMode = 1;
        private static readonly object _shuffleLock = new();
        public bool mapReloadRequired = false;

        // ▼▼▼ 快取常用的 ConVar 參照 ▼▼▼
        private ConVar? _cvTvEnable = null;
        private ConVar? _cvMatchRestartDelay = null;
        // ▲▲▲ ▲▲▲ ▲▲▲

        // ▼▼▼ 準備階段記分板標籤計時器與 0-GC 委派快取 ▼▼▼
        public CounterStrikeSharp.API.Modules.Timers.Timer? clanTagTimer = null;
        private bool _readyClanTagsCleared = false;
        private Action? _updateClanTagsNextFrameAction;
        private Action? _clearClanTagsNextFrameAction;

        // ▼▼▼ 新增：阻擋 CS2 引擎洗掉標籤的記憶體攔截器 ▼▼▼
        public MemoryFunctionVoid<CCSPlayerController, uint, string> SetClanFunc = new("CCSPlayerController::SetClan");
        // ▲▲▲ ▲▲▲ ▲▲▲

        // Pause Data
        public bool isPaused = false;
        // 【.NET 10 升級】：使用 Target-typed new
        public Dictionary<string, object> unpauseData = new() {
            { "ct", false },
            { "t", false },
            { "pauseTeam", "" }
        };

        bool isPauseCommandForTactical = false;

        // Knife Data
        public int knifeWinner = 0;
        public string knifeWinnerName = "";

        // Players Data (including admins)
        public int connectedPlayers = 0;
        private Dictionary<int, bool> playerReadyStatus = new(16);
        private Dictionary<int, CCSPlayerController> playerData = new(16);

        // Admin Data
        private Dictionary<string, string> loadedAdmins = new();

        // Timers
        public CounterStrikeSharp.API.Modules.Timers.Timer? unreadyPlayerMessageTimer = null;
        public CounterStrikeSharp.API.Modules.Timers.Timer? sideSelectionMessageTimer = null;
        public CounterStrikeSharp.API.Modules.Timers.Timer? pausedStateTimer = null;

        // ▼▼▼ 新增：刀局選邊倒數計時系統 ▼▼▼
        public CounterStrikeSharp.API.Modules.Timers.Timer? sideSelectionTimer = null;
        public int sideSelectionRemainingSeconds = 0;
        public int sideSelectionTimeLimit = 60; // 在 config.cfg 中設定的總秒數
        public int sideSelectionReminder = 10;  // 在 config.cfg 中設定的提示間隔
        // ▲▲▲ ▲▲▲ ▲▲▲

        // Each message is kept in chat display for ~13 seconds, hence setting default chat timer to 13 seconds.
        // Configurable using matchzy_chat_messages_timer_delay <seconds>
        public int chatTimerDelay = 13;

        // Game Config
        public bool isKnifeRequired = true;
        public int minimumReadyRequired = 2; // Number of ready players required start the match. If set to 0, all connected players have to ready-up to start the match.
        public bool isWhitelistRequired = false;
        public bool isSaveNadesAsGlobalEnabled = false;

        public bool isPlayOutEnabled = false;

        public bool playerHasTakenDamage = false;

        // 【.NET 10 升級】：轉換為 FrozenDictionary，讓指令查詢速度物理封頂
        public FrozenDictionary<string, Action<CCSPlayerController?, CommandInfo?>>? commandActions;

        // SQLite/MySQL Database 
        private Database database = new();
    
        // ▼▼▼ 步驟 1：官方 0.9.1 修復防指令重複執行機制 (0-GC 快取強化版) ▼▼▼
        private HashSet<string>? registeredCssCommands;
        private HashSet<string>? registeredDotCommands;
        private static bool? _cachedIsDotCssChatTrigger;

        private HashSet<string> GetRegisteredCssCommands()
        {
            if (registeredCssCommands != null) return registeredCssCommands;
            registeredCssCommands = GetType()
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .SelectMany(method => method.GetCustomAttributes<ConsoleCommandAttribute>())
                .Select(attribute => attribute.Command.ToLowerInvariant())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return registeredCssCommands;
        }

        // 【0-GC 優化】：預先建立以 '.' 開頭的映射表，免除每次聊天時執行 "css_" + commandName[1..] 的字串配置
        private HashSet<string> GetRegisteredDotCommands()
        {
            if (registeredDotCommands != null) return registeredDotCommands;
            var cssCmds = GetRegisteredCssCommands();
            var dotSet = new HashSet<string>(cssCmds.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var cmd in cssCmds)
            {
                if (cmd.StartsWith("css_", StringComparison.OrdinalIgnoreCase) && cmd.Length > 4)
                {
                    dotSet.Add("." + cmd[4..]);
                }
            }
            registeredDotCommands = dotSet;
            return registeredDotCommands;
        }

        private static bool IsDotCssChatTrigger()
        {
            if (_cachedIsDotCssChatTrigger.HasValue) return _cachedIsDotCssChatTrigger.Value;
            try
            {
                bool result = CoreConfig.PublicChatTrigger.Contains(".") || CoreConfig.SilentChatTrigger.Contains(".");
                _cachedIsDotCssChatTrigger = result;
                return result;
            }
            catch (Exception)
            {
                _cachedIsDotCssChatTrigger = false;
                return false;
            }
        }

        // 【底層修正】：統一解析 EventPlayerChat 的發言玩家（優先使用原生 Slot+1 轉 UserId，並保留舊方法保底）
        private static CCSPlayerController? GetChatPlayerFromEventUserId(int eventUserId)
        {
            int resolvedUid = NativeAPI.GetUseridFromIndex(eventUserId + 1);
            var player = Utilities.GetPlayerFromUserid(resolvedUid);
            if (player is { IsValid: true }) return player;

            player = Utilities.GetPlayerFromSlot(eventUserId);
            if (player is { IsValid: true }) return player;

            return Utilities.GetPlayerFromUserid(eventUserId);
        }
        // ▲▲▲ ▲▲▲ ▲▲▲

        public override void Load(bool hotReload) {
            
            // 【0-GC 優化】：預先綁定 NextFrame 委派，消除每秒計時器重複 new Action 的記憶體垃圾
            _updateClanTagsNextFrameAction = ExecuteUpdateReadyClanTagsOnNextFrame;
            _clearClanTagsNextFrameAction = ExecuteClearReadyClanTagsOnNextFrame;
            _ = GetRegisteredDotCommands();

            LoadAdmins();

            database.InitializeDatabase(ModuleDirectory);

            // ▼▼▼ 啟動記分板標籤計時器 ▼▼▼
            clanTagTimer?.Kill();
            _readyClanTagsCleared = false;
            clanTagTimer = AddTimer(1.0f, UpdateReadyClanTags, TimerFlags.REPEAT);

            // ▼▼▼ 新增：啟動記憶體攔截盾牌，防止引擎覆蓋準備標籤 ▼▼▼
            // SetClanFunc.Hook(OnSetClan, HookMode.Pre);
            // ▲▲▲ ▲▲▲ ▲▲▲

            // This sets default config ConVars
            Server.ExecuteCommand("execifexists MatchZy/config.cfg");

            // ▼▼▼ 快取常用的 ConVar 參照 ▼▼▼
            _cvTvEnable = ConVar.Find("tv_enable");
            _cvMatchRestartDelay = ConVar.Find("mp_match_restart_delay");

            if (!hotReload) {
                AutoStart();
            } else {
                // Pluign should not be reloaded while a match is live (this would messup with the match flags which were set)
                // Only hot-reload the plugin if you are testing something and don't want to restart the server time and again.
                UpdatePlayersMap();
                AutoStart();
            }

            // 【.NET 10 升級】：字典初始化後呼叫 ToFrozenDictionary 永久鎖定效能
            commandActions = new Dictionary<string, Action<CCSPlayerController?, CommandInfo?>>(StringComparer.OrdinalIgnoreCase) {
                { ".ready", OnPlayerReady },
                { ".r", OnPlayerReady },
                { ".forceready", OnForceReadyCommandCommand },
                { ".unready", OnPlayerUnReady },
                { ".notready", OnPlayerUnReady },
                { ".ur", OnPlayerUnReady },
                { ".stay", OnTeamStay },
                { ".switch", OnTeamSwitch },
                { ".swap", OnTeamSwitch },
                
                // ▼▼▼ 雙軌暫停系統專屬指令註冊 ▼▼▼
                { ".tech", (player, command) => TechPause(player, command) },
                { ".p", (player, command) => TacPause(player, command) },
                { ".pause", (player, command) => TacPause(player, command) },
                
                // 註冊新的專屬解除指令
                { ".unt", (player, command) => { if (player != null) HandleUntCommand(player); } },
                { ".unp", (player, command) => { if (player != null) HandleUnpCommand(player); } },
                
                // 完美封殺舊指令！只要打 .up 或 .unpause，直接跳出中文防呆提示，不觸發任何暫停解除
                { ".up", (player, command) => { if (player != null) player.PrintToChat($"{chatPrefix} {ChatColors.Default}請確認目前暫停類型，並輸入 {ChatColors.Green}.unt{ChatColors.Default} (技術) 或 {ChatColors.Green}.unp{ChatColors.Default} (戰術) 來解除！"); } },
                { ".unpause", (player, command) => { if (player != null) player.PrintToChat($"{chatPrefix} {ChatColors.Default}請確認目前暫停類型，並輸入 {ChatColors.Green}.unt{ChatColors.Default} (技術) 或 {ChatColors.Green}.unp{ChatColors.Default} (戰術) 來解除！"); } },
                // ▲▲▲ 雙軌暫停系統註冊結束 ▲▲▲

                { ".forcepause", OnForcePauseCommand },
                { ".fp", OnForcePauseCommand },
                { ".forceunpause", OnForceUnpauseCommand },
                { ".fup", OnForceUnpauseCommand },
                { ".tac", OnTacCommand },
                { ".roundknife", OnKnifeCommand },
                { ".rk", OnKnifeCommand },
                { ".playout", OnPlayoutCommand },
                { ".start", OnStartCommand },
                { ".force", OnStartCommand },
                { ".forcestart", OnStartCommand },
                { ".skipveto", OnSkipVetoCommand },
                { ".sv", OnSkipVetoCommand },
                { ".restart", OnRestartMatchCommand },
                { ".rr", OnRestartMatchCommand },
                { ".endmatch", OnEndMatchCommand },
                { ".forceend", OnEndMatchCommand },
                { ".reloadmap", OnMapReloadCommand },
                { ".settings", OnMatchSettingsCommand },
                { ".whitelist", OnWLCommand },
                { ".globalnades", OnSaveNadesAsGlobalCommand },
                { ".reload_admins", OnReloadAdmins },
                { ".tactics", OnPracCommand },
                { ".prac", OnPracCommand },
                { ".showspawns", OnShowSpawnsCommand },
                { ".hidespawns", OnHideSpawnsCommand },
                { ".dryrun", OnDryRunCommand },
                { ".dry", OnDryRunCommand },
                { ".noflash", OnNoFlashCommand },
                { ".noblind", OnNoFlashCommand },
                { ".break", OnBreakCommand },
                { ".bot", OnBotCommand },
                { ".cbot", OnCrouchBotCommand },
                { ".crouchbot", OnCrouchBotCommand },
                { ".boost", OnBoostBotCommand },
                { ".crouchboost", OnCrouchBoostBotCommand },
                { ".nobots", OnNoBotsCommand },
                { ".solid", OnSolidCommand },
                { ".impacts", OnImpactsCommand },
                { ".traj", OnTrajCommand },
                { ".pip", OnTrajCommand },
                { ".god", OnGodCommand },
                { ".ff", OnFastForwardCommand },
                { ".fastforward", OnFastForwardCommand },
                { ".clear", OnClearCommand },
                { ".match", OnMatchCommand },
                { ".uncoach", OnUnCoachCommand },
                { ".exitprac", OnMatchCommand },
                { ".stop", OnStopCommand },
                { ".help", OnHelpCommand },
                { ".t", OnTCommand },
                { ".ct", OnCTCommand },
                { ".spec", OnSpecCommand },
                { ".fas", OnFASCommand },
                { ".watchme", OnFASCommand },
                { ".last", OnLastCommand },
                { ".throw", OnRethrowCommand },
                { ".rethrow", OnRethrowCommand },
                { ".rt", OnRethrowCommand },
                { ".throwsmoke", OnRethrowSmokeCommand },
                { ".rethrowsmoke", OnRethrowSmokeCommand },
                { ".thrownade", OnRethrowGrenadeCommand },
                { ".rethrownade", OnRethrowGrenadeCommand },
                { ".rethrowgrenade", OnRethrowGrenadeCommand },
                { ".throwgrenade", OnRethrowGrenadeCommand },
                { ".rethrowflash", OnRethrowFlashCommand },
                { ".throwflash", OnRethrowFlashCommand },
                { ".rethrowdecoy", OnRethrowDecoyCommand },
                { ".throwdecoy", OnRethrowDecoyCommand },
                { ".throwmolotov", OnRethrowMolotovCommand },
                { ".rethrowmolotov", OnRethrowMolotovCommand },
                { ".timer", OnTimerCommand },
                { ".lastindex", OnLastIndexCommand },
                { ".bestspawn", OnBestSpawnCommand },
                { ".worstspawn", OnWorstSpawnCommand },
                { ".bestctspawn", OnBestCTSpawnCommand },
                { ".worstctspawn", OnWorstCTSpawnCommand },
                { ".besttspawn", OnBestTSpawnCommand },
                { ".worsttspawn", OnWorstTSpawnCommand },
                { ".savepos", OnSavePosCommand},
                { ".shuffle", OnShuffleCommand },
                { ".unshuffle", OnUnshuffleCommand },
                { ".loadpos", OnLoadPosCommand},
                { ".hp", OnHpCommand },
                { ".gg", OnGGCommand }
            }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

            // 1. 強力白名單修正：直接檢查 whitelist.cfg 檔案
            RegisterEventHandler<EventPlayerConnectFull>((@event, info) => {
                var player = @event.Userid;

                // 只有開啟 .whitelist 指令時才檢查
                // 【.NET 10 升級】：現代化模式匹配
                if (isWhitelistRequired && player is { IsValid: true, IsBot: false }) {
                    
                    // 管理員豁免
                    if (IsPlayerAdmin(player, "css_whitelist", "@css/chat")) {
                        return HookResult.Continue;
                    }

                    // 【0-GC 優化】：使用多參數 Path.Join，避免 + 字串拼接產生暫存字串
                    string wlPath = Path.Join(Server.GameDirectory, "csgo/cfg/MatchZy/whitelist.cfg");
                    bool isAllowed = false;

                    if (File.Exists(wlPath)) {
                        string playerSid = player.SteamID.ToString();
                        
                        // 【0-GC 優化】：改用 ReadLines 串流讀取 + Span 零分配比對，避免一次分配整個 string[] 陣列
                        foreach (var line in File.ReadLines(wlPath))
                        {
                            if (line.AsSpan().Trim().SequenceEqual(playerSid))
                            {
                                isAllowed = true;
                                break;
                            }
                        }
                    }

                    if (!isAllowed) {
                        // 延遲踢除，確保訊息發送
                        AddTimer(1.5f, () => {
                            if (player is { IsValid: true }) {
                                Server.ExecuteCommand($"kickid {player.UserId} \"伺 服 器 白 名 單 已 開 啟，您 不 在 白 名 單 中。\"");
                                Log($"[WHITELIST] 已踢出未授權玩家: {player.PlayerName}");
                            }
                        });
                    }
                }
                // 呼叫原生處理程序
                return EventPlayerConnectFullHandler(@event, info);
            });
            
           // 1. 斷線事件處理：整合「倒數中止」與「刀場斷線自動移除名單」
            RegisterEventHandler<EventPlayerDisconnect>((@event, info) => {
                var player = @event.Userid;
                
                //  1：排除空指標、無效實體與機器人 (Bot 離開不影響比賽，直接跳出)
                if (player is not { IsValid: true, IsBot: false }) return HookResult.Continue;
                
                int userId = (int)(player.UserId ?? -1);
                byte teamNum = player.TeamNum; 

                // --- A. 倒數期間斷線：中止倒數 ---
                //  2：只有 CT(3) 或 T(2) 的「正式玩家」斷線，才需要中止倒數！觀戰者離開不干擾開賽。
                if (matchStartCountdownTimer != null && (teamNum == 2 || teamNum == 3))
                {
                    // 安全獲取名字
                    string playerName = string.IsNullOrEmpty(player.PlayerName) ? "未知玩家" : player.PlayerName;
                    string disconnectMsg = $"{chatPrefix} {ChatColors.White}玩 家 {ChatColors.Green}{playerName} {ChatColors.White}斷 開 連 線 請 重 新 輸 入 {ChatColors.LightRed}.R {ChatColors.White}準 備";

                    // 立即停止計時器並關閉所有外掛倒數狀態
                    matchStartCountdownTimer.Kill();
                    matchStartCountdownTimer = null;
                    isCountdownActive = false;
                    matchStarted = false;

                    // ▼▼▼ Clan Tag 修復：斷線重置時同步清除標籤並重啟計時器 ▼▼▼
                    clanTagTimer?.Kill();
                    _readyClanTagsCleared = false;
                    clanTagTimer = AddTimer(1.0f, UpdateReadyClanTags, TimerFlags.REPEAT);
                    ClearReadyClanTags();
                    // ▲▲▲ ▲▲▲ ▲▲▲

                    // 物理重置我們自訂的字典與洗牌預約
                    playerReadyStatus.Clear(); 
                    isShufflePending = false; 
                    OnRestartMatchCommand(null, null); 

                    // 發送訊息到聊天框
                    Server.PrintToChatAll(disconnectMsg); 
                }

                // --- B. 關鍵補強：刀場/選邊期間斷線，靜默移除名單以防止邏輯鎖死 ---
                if (!isWarmup && !matchStarted && !isPractice)
                {
                    if (userId != -1) 
                    {
                        // 直接 Remove 即可，免除 ContainsKey 二次雜湊查找
                        playerReadyStatus.Remove(userId);
                    }

                    // 更新地圖玩家緩存，確保剩下的玩家指令（如 .stay / .switch）能被正確計算
                    UpdatePlayersMap();
                }

                // 呼叫原本可能定義在其他檔案的處理程序
                return EventPlayerDisconnectHandler(@event, info);
            });
            RegisterEventHandler<EventCsWinPanelRound>(EventCsWinPanelRoundHandler, hookMode: HookMode.Pre);
            RegisterEventHandler<EventCsWinPanelMatch>(EventCsWinPanelMatchHandler);
            RegisterEventHandler<EventRoundStart>(EventRoundStartHandler);
            RegisterEventHandler<EventRoundFreezeEnd>(EventRoundFreezeEndHandler);
            RegisterEventHandler<EventPlayerGivenC4>(EventPlayerGivenC4);
            RegisterEventHandler<EventPlayerDeath>(EventPlayerDeathPreHandler, hookMode: HookMode.Pre);
            RegisterListener<Listeners.OnEntitySpawned>(OnEntitySpawnedHandler);

            // 2. 鐵腕版：倒數期間絕對禁止換隊與觀戰
            AddCommandListener("jointeam", (player, info) =>
            {
                // 【.NET 10 升級】：模式匹配
                if (player is not { IsValid: true } || player.IsBot || isSleep) return HookResult.Continue;

                // --- 核心邏輯：只要正在倒數中，管你在不在熱身，通通不准換隊 ---
                if (matchStartCountdownTimer != null || isCountdownActive)
                {
                    player.PrintToChat($"{chatPrefix} 倒 數 期 間 禁 止 切 換 隊 伍 或 觀 戰");
                    return HookResult.Stop; 
                }

                // 刀局結束後的「等待選邊期間」，絕對禁止換隊與觀戰！
                if (isSideSelectionPhase)
                {
                    player.PrintToChat($"{chatPrefix} 選 邊 期 間，禁 止 切 換 隊 伍 或 觀 戰");
                    return HookResult.Stop; 
                }

                // 1. 如果是熱身階段（且沒在倒數，也不是在選邊），允許自由換隊、自由去觀戰
                if (isWarmup) return HookResult.Continue;

                // 2. 比賽正式開始後（包含刀局與正賽）
                if (matchStarted)
                {
                    byte playerTeam = player.TeamNum;

                    // 【關鍵差別點一：刀局期間全面封鎖】
                    if (isKnifeRound) 
                    {
                        string targetTeam = info.ArgByIndex(1);
                        if ((playerTeam == 2 || playerTeam == 3) && (targetTeam is "0" or "1" or "2" or "3"))
                        {
                            player.PrintToChat($"{chatPrefix} 刀 局 期 間，禁 止 互 換 隊 伍");
                            return HookResult.Stop; 
                        }
                    }

                    // 【關鍵差別點二：LIVE正賽期間（非刀局），保護補位機制，但鎖死場上選手】
                    // 情況 A：如果你目前是「觀 spectator (1)」或「剛連線未分配 (0)」
                    // 允許你自由選擇隊伍 (包含點選自動選擇 0、加入 T 2、加入 CT 3) 來補位！
                    if (playerTeam == 0 || playerTeam == 1)
                    {
                        return HookResult.Continue; 
                    }

                    // 情況 B：如果你目前已經是場上的「T (2)」或「CT (3)」選手
                    // 絕對禁止你使用任何指令 (包含 0 自動、1 觀戰、2 T、3 CT) 逃跑或換隊！
                    if (playerTeam == 2 || playerTeam == 3)
                    {
                        player.PrintToChat($"{chatPrefix} 比 賽 已 開 始，禁 止 切 換 隊 伍");
                        return HookResult.Stop; 
                    }
                }

                return HookResult.Continue;
            });

            // --- 修正版：攔截倒數期間的所有隊伍變動廣播 ---
            RegisterEventHandler<EventPlayerTeam>((@event, info) =>
            {
                // 只要計時器正在跑，或者開關是開啟的，就絕對靜音
                if (matchStartCountdownTimer != null || isCountdownActive)
                {
                    @event.Silent = true; 
                    return HookResult.Changed;
                }

                // ▼ 若在熱身階段且計時器因先前比賽而處於休眠狀態，立刻喚醒並同步標籤
                if (isWarmup && readyAvailable && !matchStarted && clanTagTimer == null)
                {
                    UpdateReadyClanTags();
                }

                return HookResult.Continue;
            }, HookMode.Pre);
            
            // 徹底禁用 ESC 投票系統
            AddCommandListener("callvote", (player, info) =>
            {
                // 完美防禦：正賽與刀局也全面禁用 ESC 換圖
                if (player != null && (isMatchSetup || isCountdownActive || isSideSelectionPhase || isKnifeRound || matchStarted)) 
                {
                    player.PrintToChat($"{chatPrefix} 比 賽 進 行 中 ，內 建 投 票 功 能 已 被 禁 用");
                    return HookResult.Stop; 
                }
                return HookResult.Continue; 
            });
            AddCommandListener("noclip", OnConsoleNoClip);

            // 徹底封死控制台發起的跨外掛投票指令 (加入 css_slayer_vote_internal 防護)
            AddCommandListener("css_rtv", BlockVoteInCriticalPhases);
            AddCommandListener("css_vshuffle", BlockVoteInCriticalPhases);
            AddCommandListener("css_vunshuffle", BlockVoteInCriticalPhases);
            AddCommandListener("css_slayer_vote_internal", BlockVoteInCriticalPhases);
            
            // ▼▼▼ 絕對關鍵：利用原生 CommandListener 徹底攔截 .asay 聊天發送 ▼▼▼
            AddCommandListener("say", OnPlayerChatSay);
            AddCommandListener("say_team", OnPlayerChatSay);
            // ▲▲▲ ▲▲▲ ▲▲▲ 

            RegisterEventHandler<EventRoundEnd>((@event, info) =>
            {
                // 原有的 RoundEnd 邏輯...
                if (!isKnifeRound) return HookResult.Continue;

                DetermineKnifeWinner();
                @event.Winner = knifeWinner;
                int finalEvent = 10;
                if (knifeWinner == 3) {
                    finalEvent = 8;
                } else if (knifeWinner == 2) {
                    finalEvent = 9;
                }
                @event.Reason = finalEvent;
                isSideSelectionPhase = true;
                isKnifeRound = false;
                StartAfterKnifeWarmup();

                // ▼▼▼ 新增：啟動選邊倒數計時器 ▼▼▼
                StartSideSelectionTimer();
                // ▲▲▲ ▲▲▲ ▲▲▲

                return HookResult.Changed;
            }, HookMode.Pre);

           RegisterEventHandler<EventRoundEnd>((@event, info) => {
                try 
                {
                    if (isDryRun)
                    {
                        StartPracticeMode();
                        isDryRun = false;
                        return HookResult.Continue;
                    }
                    if (!isMatchLive) return HookResult.Continue;
                    HandlePostRoundEndEvent(@event);
                    return HookResult.Continue;
                }
                catch (Exception e)
                {
                    Log($"[EventRoundEnd FATAL] An error occurred: {e.Message}");
                    return HookResult.Continue;
                }

            }, HookMode.Post);


            RegisterListener<Listeners.OnMapStart>(mapName => {
                
                // ▼▼▼ 確保每次換地圖，隨機分隊開關都會強制重置為關閉 ▼▼▼
                isShufflePending = false; 

                AddTimer(1.0f, () => {
                    // 核心修正：清理緩存，但不手動指定 CT/T
                    ResetTeamDataCaches(); 

                    // ▼▼▼ 啟動記分板標籤計時器 ▼▼▼
                    clanTagTimer?.Kill();
                    _readyClanTagsCleared = false;
                    clanTagTimer = AddTimer(1.0f, UpdateReadyClanTags, TimerFlags.REPEAT);
                    // ▲▲▲ ▲▲▲ ▲▲▲

                    if (!isMatchSetup) {
                        // 一般路人局：自動啟動
                        AutoStart();
                    } else {
                        // 正式比賽 (JSON)：僅刷新隊名
                        SetTeamNames(); 
                    }
                });
            });


            RegisterEventHandler<EventPlayerDeath>((@event, info) => {
                var victim = @event.Userid;
                var attacker = @event.Attacker;

                // 1. 記錄是誰殺了這名玩家 (寫入死亡筆記本)
                if (IsPlayerValid(victim) && IsPlayerValid(attacker))
                {
                    int victimId = (int)victim!.UserId!;
                    int attackerId = (int)attacker!.UserId!;
                    
                    // 排除自殺，記錄擊殺者 ID
                    if (victimId != attackerId)
                    {
                        playerKillers[victimId] = attackerId; 
                    }
                }

                // 2. 保留原本熱身階段發錢的邏輯
                if (!isWarmup) return HookResult.Continue;
                if (clanTagTimer == null && readyAvailable && !matchStarted) UpdateReadyClanTags();
                if (!IsPlayerValid(victim)) return HookResult.Continue;
                if (victim!.InGameMoneyServices != null) victim.InGameMoneyServices.Account = 16000;
                return HookResult.Continue;
            });

            RegisterEventHandler<EventPlayerHurt>((@event, info) =>
            {
                // 【0-GC 交火熱區優化】：若既不是正式開賽也不是練習模式（例如一般熱身對槍），直接短路跳出，免除跨 C++ 轉換指標
                if (!matchStarted && !isPractice) return HookResult.Continue;

                CCSPlayerController? attacker = @event.Attacker;
                CCSPlayerController? victim = @event.Userid;

                if (!IsPlayerValid(attacker) || !IsPlayerValid(victim)) return HookResult.Continue;

                if (isPractice && victim!.IsBot)
                {
                    int damage = @event.DmgHealth;
                    int postDamageHealth = @event.Health;
                    PrintToPlayerChat(attacker!, Localizer["matchzy.pracc.damage", damage, victim.PlayerName, postDamageHealth]);
                    return HookResult.Continue;
                }

                if (attacker!.IsBot && !(@event.DmgHealth > 0 || @event.DmgArmor > 0))
                    return HookResult.Continue;

                if (matchStarted && victim!.TeamNum != attacker.TeamNum) 
                {
                    if (victim.UserId is int targetId)
                    {
                        UpdatePlayerDamageInfo(@event, targetId);
                        if (attacker != victim) playerHasTakenDamage = true;
                    }
                }

                return HookResult.Continue;
            });

           // ▼▼▼ 核心修正 1：明確指定 HookMode.Pre，取得訊息送出前的攔截權限 ▼▼▼
           RegisterEventHandler<EventPlayerChat>((@event, info) => {

                // --- [第一步修正] 頂端攔截邏輯：隱藏開賽指令與倒數期間雜訊 ---
                // 【0-GC 極致優化】：全程優先以 ReadOnlySpan 進行切片與比對，避免一般聊天無差別配置 ToLower() 字串垃圾
                ReadOnlySpan<char> originalMessageSpan = @event.Text.AsSpan().Trim();
                if (originalMessageSpan.IsEmpty) return HookResult.Continue;

                int currentEventUserId = @event.Userid; 

                // =========================================================================
                // 【跨外掛防禦網】：針對 SLAYER_PanoramaVote 的 RTV 與 Vote 指令攔截 (0-GC Span 比對)
                //  =========================================================================
                if (originalMessageSpan.StartsWith(".rtv", StringComparison.OrdinalIgnoreCase) || 
                    originalMessageSpan.StartsWith(".vote", StringComparison.OrdinalIgnoreCase)) {
                    
                    // 完美防禦：加入 isKnifeRound 與 matchStarted，徹底禁止正賽呼叫投票面板！
                    if (isMatchSetup || isCountdownActive || isSideSelectionPhase || isKnifeRound || matchStarted) {
                        
                        var chatPlayer = GetChatPlayerFromEventUserId(currentEventUserId);
                        if (chatPlayer != null && chatPlayer.IsValid) {
                            if (isMatchSetup) {
                                chatPlayer.PrintToChat($"{chatPrefix} 正 式 比 賽 (BO1/BO3) 期 間，禁 止 發 起 任 何 投 票");
                                chatPlayer.PrintToCenter("正 式 比 賽 期 間 ， 禁 止 發 起 投 票");
                            } else {
                                chatPlayer.PrintToChat($"{chatPrefix} 比 賽 進 行 中 ，禁 止 發 起 任 何 投 票");
                                chatPlayer.PrintToCenter("比 賽 進 行 中 ， 禁 止 發 起 投 票");
                            }
                        }
                        // 回傳 Handled 直接把這句話吃掉，投票外掛根本收不到這個指令
                        return HookResult.Handled; 
                    }
                }

                // =========================================================================
                // 分流：防盲目觸發、精準驗證第 10 票、手動寫入紀錄 (0-GC Span 比對)
                // =========================================================================
                bool isReadyCmd = originalMessageSpan.Equals(".r", StringComparison.OrdinalIgnoreCase) || 
                                  originalMessageSpan.Equals(".ready", StringComparison.OrdinalIgnoreCase);

                if (isReadyCmd) {
                    
                    // 倒數中「或者卡在選邊時」，絕對禁止任何準備或洗牌邏輯！
                    if (isCountdownActive || isSideSelectionPhase) {
                        return HookResult.Handled; // 直接吃掉指令，不給任何反應
                    }

                    if (!matchStarted && readyAvailable) {
                        
                        // 取出發言的玩家（雙重保險解析）
                        var chatPlayer = GetChatPlayerFromEventUserId(currentEventUserId);
                        if (chatPlayer is { IsValid: true }) {
                            
                            // ▼ 防呆（.NET 10 零 GC 配置）：若為教練身分，直接攔截 .r 並回傳 Handled，不觸發洗牌也不往下傳遞
                            if (matchzyTeam1.coach.Contains(chatPlayer) || matchzyTeam2.coach.Contains(chatPlayer)) {
                                PrintToPlayerChat(chatPlayer, $" 你 目 前 為 {ChatColors.Green}教練身分{ChatColors.Default}，無 需 輸 入 {ChatColors.Green}.R{ChatColors.Default} 準 備！");
                                return HookResult.Handled;
                            }

                            // 觀戰者或未選隊玩家不計入準備，直接放行交給原生邏輯處理
                            if (chatPlayer.TeamNum != 2 && chatPlayer.TeamNum != 3) {
                                return HookResult.Continue;
                            }

                            int uid = (int)(chatPlayer.UserId ?? -1);

                            // 2. 身分驗證：檢查他是不是「已經準備過」了？
                            bool isAlreadyReady = playerReadyStatus.TryGetValue(uid, out bool readyVal) && readyVal;

                            // 3. 只有「還沒準備的玩家」投下的票才算數！(防亂刷 .r)
                            if (!isAlreadyReady) {
                                
                                int currentReadyCount = GetReadyPlayersCount();

                                // 4. 檢查：加上他這神聖的一票後，是不是剛好滿門檻？
                                if ((currentReadyCount + 1) >= minimumReadyRequired) {
                                    
                                    if (isShufflePending) {
                                        // 決定性的最後一票！
                                        
                                        // 5. 手動幫他把紀錄寫進去！
                                        playerReadyStatus[uid] = true;

                                        // ▼▼▼ 瞬間更新記分板標籤，確保最後一人打勾也能無延遲顯示 ▼▼▼
                                        UpdateReadyClanTags();

                                        // 啟動洗牌與秒開
                                        ExecuteShuffleLogic();     
                                        
                                        // 吃掉指令，不讓它往下走去干擾原生系統
                                        return HookResult.Handled; 
                                    }
                                }
                            }
                        }
                    }
                }

                // 2. 如果倒數已經在跑，擋掉所有一般發話（0-GC Span Contains 比對，免除 ToString()）
                if (isCountdownActive && !originalMessageSpan.Contains("倒數：", StringComparison.Ordinal)) {
                    return HookResult.Handled;
                }
                // --- [第一步結束] ---

                // 【0-GC 極速短路】：若不是倒數中，且開頭第一個字元不是 '.'，代表只是普通玩家打字聊天，直接 0-GC 放行！
                if (originalMessageSpan[0] != '.') {
                    return HookResult.Continue;
                }

                int index = currentEventUserId + 1; // 這裡也同步改用安全變數
                var playerUserId = NativeAPI.GetUseridFromIndex(index);

                // 【優化替換 2】：移除 .Split 與 string.Join，改用內建 Span 高效能切片完美無損分割
                int spaceIndex = originalMessageSpan.IndexOf(' ');
                string messageCommand;
                string messageCommandArg;

                if (spaceIndex == -1) {
                    messageCommand = originalMessageSpan.ToString();
                    messageCommandArg = string.Empty;
                } else {
                    messageCommand = originalMessageSpan[..spaceIndex].ToString();
                    messageCommandArg = originalMessageSpan[(spaceIndex + 1)..].ToString();
                }

                // ▼▼▼ 步驟 2：官方 0.9.1 修復防指令重複執行機制 (0-GC 快取比對，免除 ToLower 與字串相加) ▼▼▼
                if (messageCommand.Length > 1 && IsDotCssChatTrigger() && GetRegisteredDotCommands().Contains(messageCommand))
                {
                    return HookResult.Continue;
                }
                // ▲▲▲ ▲▲▲ ▲▲▲

                CCSPlayerController? player = null;
                if (playerData.TryGetValue(playerUserId, out CCSPlayerController? value)) {
                    player = value;
                }

                if (player == null) {
                    UpdatePlayersMap();
                    playerData.TryGetValue(playerUserId, out player);
                }

                // 【0-GC 優化】：commandActions 已為 OrdinalIgnoreCase，直接以無空白時重用 messageCommand 免除 .ToLower() 垃圾
                string rawMessage = spaceIndex == -1 ? messageCommand : originalMessageSpan.ToString();

                // Handling player commands
                if (commandActions != null && commandActions.TryGetValue(rawMessage, out var action)) {
                    action(player, null);

                    // ▼▼▼ 當玩家輸入準備、取消準備、或執行重置回熱身指令時，瞬間同步並喚醒記分板標籤 ▼▼▼
                    if (isReadyCmd ||
                        originalMessageSpan.Equals(".unready", StringComparison.OrdinalIgnoreCase) ||
                        originalMessageSpan.Equals(".notready", StringComparison.OrdinalIgnoreCase) ||
                        originalMessageSpan.Equals(".ur", StringComparison.OrdinalIgnoreCase) ||
                        (isWarmup && clanTagTimer == null))
                    {
                        UpdateReadyClanTags();
                    }
                    // ▲▲▲ ▲▲▲ ▲▲▲
                }
                else if (originalMessageSpan.StartsWith(".map", StringComparison.OrdinalIgnoreCase))
                {
                    // 把 isSideSelectionPhase 一併加入鎖定條件
                    if (isMatchSetup || isSideSelectionPhase)
                    {
                        Server.PrintToChatAll($"{chatPrefix} {ChatColors.Orange}正 式 比 賽 或 選 邊 期 間{ChatColors.Default}，禁止更換！");
                        return HookResult.Continue;
                    }
                    HandleMapChangeCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".restore", StringComparison.OrdinalIgnoreCase))
                {
                    HandleRestoreCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".savenade", StringComparison.OrdinalIgnoreCase) || originalMessageSpan.StartsWith(".sn", StringComparison.OrdinalIgnoreCase))
                {
                    HandleSaveNadeCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".delnade", StringComparison.OrdinalIgnoreCase) || originalMessageSpan.StartsWith(".dn", StringComparison.OrdinalIgnoreCase))
                {
                    HandleDeleteNadeCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".deletenade", StringComparison.OrdinalIgnoreCase))
                {
                    HandleDeleteNadeCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".importnade", StringComparison.OrdinalIgnoreCase) || originalMessageSpan.StartsWith(".in", StringComparison.OrdinalIgnoreCase))
                {
                    HandleImportNadeCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".listnades", StringComparison.OrdinalIgnoreCase) || originalMessageSpan.StartsWith(".lin", StringComparison.OrdinalIgnoreCase))
                {
                    HandleListNadesCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".loadnade", StringComparison.OrdinalIgnoreCase) || originalMessageSpan.StartsWith(".ln", StringComparison.OrdinalIgnoreCase))
                {
                    HandleLoadNadeCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".spawn", StringComparison.OrdinalIgnoreCase))
                {
                    if (player != null) HandleSpawnCommand(player, messageCommandArg, player.TeamNum, "spawn");
                }
                else if (originalMessageSpan.StartsWith(".ctspawn", StringComparison.OrdinalIgnoreCase) || originalMessageSpan.StartsWith(".cts", StringComparison.OrdinalIgnoreCase))
                {
                    HandleSpawnCommand(player, messageCommandArg, (byte)CsTeam.CounterTerrorist, "ctspawn");
                }
                else if (originalMessageSpan.StartsWith(".tspawn", StringComparison.OrdinalIgnoreCase) || originalMessageSpan.StartsWith(".ts", StringComparison.OrdinalIgnoreCase))
                {
                    HandleSpawnCommand(player, messageCommandArg, (byte)CsTeam.Terrorist, "tspawn");
                }
                else if (originalMessageSpan.StartsWith(".team1", StringComparison.OrdinalIgnoreCase))
                {
                    HandleTeamNameChangeCommand(player, messageCommandArg, 1);
                }
                else if (originalMessageSpan.StartsWith(".team2", StringComparison.OrdinalIgnoreCase))
                {
                    HandleTeamNameChangeCommand(player, messageCommandArg, 2);
                }
                else if (originalMessageSpan.StartsWith(".rcon", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsPlayerAdmin(player, "css_rcon", "@css/rcon"))
                    {
                        // ▼▼ 補上官方新版安全紀錄，並自動呼叫 MatchZySecurity 遮蔽敏感資訊 ▼▼
                        Log($"[RCON] {player!.PlayerName} ({player.SteamID}) executed: {MatchZySecurity.RedactConsoleCommand(messageCommandArg)}");
                        // ▲▲ ▲▲ ▲▲
                        
                        Server.ExecuteCommand(messageCommandArg);
                        ReplyToUserCommand(player, "Command sent successfully!");
                    }
                    else
                    {
                        SendPlayerNotAdminMessage(player);
                    }
                }
                else if (originalMessageSpan.StartsWith(".coach", StringComparison.OrdinalIgnoreCase))
                {
                    HandleCoachCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".ban", StringComparison.OrdinalIgnoreCase))
                {
                    if (player != null) HandeMapBanCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".pick", StringComparison.OrdinalIgnoreCase))
                {
                    if (player != null) HandeMapPickCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".back", StringComparison.OrdinalIgnoreCase))
                {
                    if (player != null) HandleBackCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".delay", StringComparison.OrdinalIgnoreCase))
                {
                    if (player != null) HandleDelayCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".throwindex", StringComparison.OrdinalIgnoreCase))
                {
                    if (player != null) HandleThrowIndexCommand(player, messageCommandArg);
                }
                else if (originalMessageSpan.StartsWith(".throwidx", StringComparison.OrdinalIgnoreCase))
                {
                    if (player != null) HandleThrowIndexCommand(player, messageCommandArg);
                }

                return HookResult.Continue;
            }, HookMode.Pre); // <--- 加入 HookMode.Pre 確保 HookResult.Handled 生效！

            RegisterEventHandler<EventPlayerBlind>((@event, info) =>
            {
                if (!isPractice) return HookResult.Continue;

                CCSPlayerController? player = @event.Userid;
                CCSPlayerController? attacker = @event.Attacker;

                if (!IsPlayerValid(player) || !IsPlayerValid(attacker)) return HookResult.Continue;

                if (attacker!.IsValid)
                {
                    double roundedBlindDuration = Math.Round(@event.BlindDuration, 2);
                    PrintToPlayerChat(attacker, Localizer["matchzy.pracc.blind", player!.PlayerName, roundedBlindDuration]);
                }
                var userId = player!.UserId;
                if (userId != null && noFlashList.Contains((int)userId))
                {
                    Server.NextFrame(() => KillFlashEffect(player));
                }

                return HookResult.Continue;
            });

            RegisterEventHandler<EventSmokegrenadeDetonate>(EventSmokegrenadeDetonateHandler);
            RegisterEventHandler<EventFlashbangDetonate>(EventFlashbangDetonateHandler);
            RegisterEventHandler<EventHegrenadeDetonate>(EventHegrenadeDetonateHandler);
            RegisterEventHandler<EventMolotovDetonate>(EventMolotovDetonateHandler);
            RegisterEventHandler<EventDecoyStarted>(EventDecoyDetonateHandler);
            
            // ============================
            Console.WriteLine($"[{ModuleName} {ModuleVersion} LOADED] MatchZy by WD- (https://github.com/shobhit-pathak/)");
        } // 結束 Load 函數

        public override void Unload(bool hotReload)
{
    // SetClanFunc.Unhook(OnSetClan, HookMode.Pre);
    clanTagTimer?.Kill();
    clanTagTimer = null;
    CancelSideSelectionTimer();
    matchStartCountdownTimer?.Kill();
    matchStartCountdownTimer = null;
    base.Unload(hotReload);
}

        // ▼▼▼ 絕對關鍵：利用原生 CommandListener 徹底攔截 .asay 聊天發送 (0-GC Span 強化版) ▼▼▼
        private HookResult OnPlayerChatSay(CCSPlayerController? player, CommandInfo info)
        {
            if (player is not { IsValid: true }) return HookResult.Continue;

            string message = info.GetArg(1);
            if (string.IsNullOrWhiteSpace(message)) return HookResult.Continue;

            ReadOnlySpan<char> msgSpan = message.AsSpan().Trim();

            // 【0-GC 優化】：直接用 Span 不分大小寫比對，一般玩家打字聊天 0 字串配置瞬間放行！
            if (msgSpan.StartsWith(".asay", StringComparison.OrdinalIgnoreCase))
            {
                if (IsPlayerAdmin(player, "css_asay", "@css/chat"))
                {
                    // 擷取 .asay 後面的內容 (擷取5個字元之後的字串)，避免破壞原始大小寫
                    string adminMsg = "";
                    if (msgSpan.Length > 5)
                    {
                        adminMsg = msgSpan[5..].Trim().Trim('"').ToString();
                    }

                    if (!string.IsNullOrEmpty(adminMsg))
                    {
                        // 1. 左下角聊天室廣播 (管理員身分)
                        Server.PrintToChatAll($"{adminChatPrefix} {adminMsg}");
                        
                        // 2. 畫面正中央 HUD
                        foreach (var p in Utilities.GetPlayers())
                        {
                            if (p is { IsValid: true, IsBot: false })
                            {
                                p.PrintToCenter(adminMsg);
                            }
                        }
                    }
                    else
                    {
                        ReplyToUserCommand(player, Localizer["matchzy.cc.usage", ".asay <message>"]);
                    }
                }
                else
                {
                    SendPlayerNotAdminMessage(player);
                }

                // ★ 關鍵：使用 HookResult.Stop 徹底阻斷 CS2 原生 say 指令，玩家聊天框就不會出現原來的打字內容！
                return HookResult.Stop;
            }

            return HookResult.Continue;
        }
        // ▲▲▲ ▲▲▲ ▲▲▲ 

        // ==========================================
        // --- 指令函數與核心修正代碼 ---
        // ==========================================

        // --- 核心修正：重新定義人數統計邏輯，完全排除觀戰者、離線玩家與教練 ---
        public int GetReadyPlayersCount()
        {
            int count = 0;
            // 【.NET 10 升級】：字典解構 + 原生 HashSet O(1) 查詢，0 GC 額外記憶體配置
            foreach (var (key, value) in playerReadyStatus)
            {
                if (value == true)
                {
                    var player = Utilities.GetPlayerFromUserid(key);
                    // 超強防護網：必須「IsValid 且在線 (PlayerConnected) 且在 T/CT 隊上 且非教練」才算人數
                    if (player is { IsValid: true, Connected: PlayerConnectedState.Connected } && 
                        (player.TeamNum == 2 || player.TeamNum == 3) &&
                        !matchzyTeam1.coach.Contains(player) &&
                        !matchzyTeam2.coach.Contains(player))
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        private void UpdateReadyClanTags()
        {
            // 1. 只要進入「倒數、刀局、選邊、正賽、練習模式」，立刻銷毀計時器，徹底停止背景空轉！
            if (matchStarted || isCountdownActive || isKnifeRound || isSideSelectionPhase || isMatchLive || isPractice)
            {
                clanTagTimer?.Kill();
                clanTagTimer = null;

                if (!_readyClanTagsCleared)
                {
                    _readyClanTagsCleared = true;
                    ClearReadyClanTags();
                }
                return;
            }

            // 2. 如果還沒進入比賽，但處於非熱身狀態（例如剛換圖的第 1 秒或勝利結算畫面），只清空標籤，不銷毀計時器！
            if (!isWarmup || !readyAvailable)
            {
                if (!_readyClanTagsCleared)
                {
                    _readyClanTagsCleared = true;
                    ClearReadyClanTags();
                }
                return;
            }

            // 3. 確定處於熱身準備階段：如果計時器之前被殺掉了（例如打完 .rr 或退回熱身），自動復活計時器！
            if (clanTagTimer == null)
            {
                clanTagTimer = AddTimer(1.0f, UpdateReadyClanTags, TimerFlags.REPEAT);
            }

            _readyClanTagsCleared = false;
            Server.NextFrame(_updateClanTagsNextFrameAction ??= ExecuteUpdateReadyClanTagsOnNextFrame);
        }

        private void ExecuteUpdateReadyClanTagsOnNextFrame()
        {
            foreach (var p in Utilities.GetPlayers())
            {
                if (p is not { IsValid: true, IsBot: false, IsHLTV: false } || !p.UserId.HasValue) 
                    continue;

                if (p.TeamNum != 2 && p.TeamNum != 3)
                {
                    if (p.Clan == " ✔ " || p.Clan == " ✖ " || p.Clan == " 教 練 ")
                    {
                        p.Clan = "";
                        Utilities.SetStateChanged(p, "CCSPlayerController", "m_szClan"); 
                    }
                    continue;
                }

                // ▼ 若該玩家是教練，在熱身階段也強制維持 [反恐教練] / [恐怖教練]，不被 ✔ 或 ✖ 覆蓋
                if (matchzyTeam1.coach.Contains(p) || matchzyTeam2.coach.Contains(p))
                {
                    string coachTag = p.TeamNum == 3 ? " 教 練 " : " 教 練 ";
                    if (p.Clan != coachTag)
                    {
                        p.Clan = coachTag;
                        Utilities.SetStateChanged(p, "CCSPlayerController", "m_szClan");
                    }
                    continue;
                }

                int uid = p.UserId.Value;
                bool isReady = playerReadyStatus.TryGetValue(uid, out var ready) && ready;

                string targetTag = isReady ? " ✔ " : " ✖ ";
                if (p.Clan != targetTag)
                {
                    p.Clan = targetTag;
                    Utilities.SetStateChanged(p, "CCSPlayerController", "m_szClan"); 
                }
            }
        }

        private void ClearReadyClanTags()
        {
            Server.NextFrame(_clearClanTagsNextFrameAction ??= ExecuteClearReadyClanTagsOnNextFrame);
        }

        private void ExecuteClearReadyClanTagsOnNextFrame()
        {
            foreach (var p in Utilities.GetPlayers())
            {
                if (p is not { IsValid: true, IsBot: false, IsHLTV: false }) 
                    continue;

                if (p.Clan == " ✔ " || p.Clan == " ✖ ")
                {
                    p.Clan = "";
                    Utilities.SetStateChanged(p, "CCSPlayerController", "m_szClan"); 
                }
            }
        }

        // ▼▼▼ 新增：沒收 CS2 引擎修改標籤的權限（0-GC 短路順序優化版） ▼▼▼
        private HookResult OnSetClan(DynamicHook hook)
        {
            // 1. 純熱身階段直接攔截引擎（不需跨 C++ 封裝指標），保護 ✔ 與 ✖
            if (isWarmup && readyAvailable && !matchStarted && !isCountdownActive && !isKnifeRound && !isSideSelectionPhase && !isMatchLive && !isPractice)
            {
                return HookResult.Handled;
            }

            // 2. 非熱身階段：僅在場上有教練時才跨 C++ 取得玩家指標，阻擋引擎蓋掉教練標籤
            if (matchzyTeam1.coach.Count > 0 || matchzyTeam2.coach.Count > 0)
            {
                var player = hook.GetParam<CCSPlayerController>(0);
                if (player is { IsValid: true } && (matchzyTeam1.coach.Contains(player) || matchzyTeam2.coach.Contains(player)))
                {
                    return HookResult.Handled;
                }
            }

            return HookResult.Continue; 
        }

        // 專門用來擋控制台跨外掛投票的共用函數
        private HookResult BlockVoteInCriticalPhases(CCSPlayerController? player, CommandInfo info)
        {
            CCSPlayerController? targetPlayer = player;
            
            // 如果是伺服器代理轉發的指令 (player 會是 null)，我們從第一個隱藏參數把玩家 Slot 抓出來
            if (targetPlayer == null && int.TryParse(info.GetArg(1), out int slot))
            {
                targetPlayer = Utilities.GetPlayerFromSlot(slot);
            }

            if (targetPlayer is not { IsValid: true }) return HookResult.Continue;

            // 1. 【新增防護】：如果是 BO1/BO3 正式比賽，無論如何全面禁止投票！
            if (isMatchSetup)
            {
                targetPlayer.PrintToChat($"{chatPrefix} 正 式 比 賽 (BO1/BO3) 期 間，禁 止 發 起 任 何 投 票");
                targetPlayer.PrintToCenter("正 式 比 賽 期 間 ， 禁 止 發 起 投 票");
                return HookResult.Stop; 
            }

            // 2. 【原有防護】：一般路人局的「倒數/選邊/刀局/正賽」期間，禁止干擾
            // 完美防禦：加入刀局與正賽鎖定
            if (isCountdownActive || isSideSelectionPhase || isKnifeRound || matchStarted)
            {
                targetPlayer.PrintToChat($"{chatPrefix} 比 賽 進 行 中，禁 止 發 起 任 何 投 票");
                targetPlayer.PrintToCenter("比 賽 進 行 中 ， 禁 止 發 起 投 票");
                return HookResult.Stop; 
            }

            return HookResult.Continue;
        }

        // 這邊結束
        [ConsoleCommand("css_shuffle", "預約隨機分隊")]
        [CommandHelper(whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
        public void OnShuffleCommand(CCSPlayerController? player, CommandInfo? command) {
            if (player != null && !IsPlayerAdmin(player)) {
                return;
            }

            if (isMatchSetup) { 
                ReplyToUserCommand(player, "比 賽 已 開 始，無 法 隨 機 分 隊");
                return;
            }

            // 選邊期間絕對禁止洗牌，保護勝方權益！
            if (isSideSelectionPhase) {
                ReplyToUserCommand(player, "選 邊 期 間，無 法 更 改 隊 伍 設 定");
                return;
            }

            if (!isWarmup) {
                ReplyToUserCommand(player, $"比 賽 已 開 始，無 法 隨 機 分 隊");
                return;
            }

            // 【加入這一段防護】
            if (isCountdownActive || matchStartCountdownTimer != null) {
                ReplyToUserCommand(player, "正 在 倒 數 準 備 開 賽，無 法 開 啟 隨 機 分 隊");
                return;
            }

            isShufflePending = true;
            
            // 完美修正：把廣播包起來，判斷是誰下達的指令！
            if (player != null) {
                // 1. 真人管理員手手動輸入 ➔ 聊天室廣播給大家聽
                Server.PrintToChatAll($"{chatPrefix} 管 理 員「 {ChatColors.Lime}已 開 啟 隨 機 隊 伍 分 配 {ChatColors.Default}」 將 自 動 洗 牌");
                
                // 2. ★ 修正：使用 PrintToCenter 來顯示畫面下方提示 ★
                foreach (var p in Utilities.GetPlayers())
                {
                    if (p is { IsValid: true, IsBot: false } && (p.TeamNum == 2 || p.TeamNum == 3))
                    {
                        p.PrintToCenter("已 開 啟 隨 機 隊 伍 分 配");
                    }
                }
            } else {
                // 投票系統後台觸發 (player 為 null) ➔ 保持安靜，只在後台留紀錄
                Console.WriteLine("[MatchZy] 投票系統後台指令：已開啟隨機隊伍分配");
            }
        }

        [ConsoleCommand("css_unshuffle", "取消隨機分隊")]
        [CommandHelper(whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
        public void OnUnshuffleCommand(CCSPlayerController? player, CommandInfo? command) {
            if (player != null && !IsPlayerAdmin(player)) {
                return;
            }

            // 選邊期間也絕對禁止取消洗牌！
            if (isSideSelectionPhase) {
                ReplyToUserCommand(player, "選 邊 期 間，無 法 更 改 隊 伍 設 定");
                return;
            }

            // 【加入這一段防護】
            if (isCountdownActive || matchStartCountdownTimer != null) {
                ReplyToUserCommand(player, "正 在 倒 數 準 備 開 賽，無 法 更 改 設 定");
                return;
            }

            isShufflePending = false;

            // 完美修正：把廣播包起來，判斷是誰下達的指令！
            if (player != null) {
                // 1. 聊天室廣播給大家聽
                Server.PrintToChatAll($"{chatPrefix} 管 理 員「 {ChatColors.Orange}已 取 消 隨 機 隊 伍 分 配 {ChatColors.Default}」 維 持 隊 伍 不 變");
                
                // 2. ★ 修正：使用 PrintToCenter 來顯示畫面下方提示 ★
                foreach (var p in Utilities.GetPlayers())
                {
                    if (p is { IsValid: true, IsBot: false } && (p.TeamNum == 2 || p.TeamNum == 3))
                    {
                        p.PrintToCenter("已 取 消 隨 機 隊 伍 分 配");
                    }
                }
            } else {
                // 投票系統後台觸發 (player 為 null) ➔ 保持安靜，只在後台留紀錄
                Console.WriteLine("[MatchZy] 投票系統後台指令：已取消隨機隊伍分配");
            }
        }

        // =========================================================================
        // 專門照顧 Utility.cs#L267 與其他檔案呼叫的舊名字（不帶參數版）
        // =========================================================================
        public void ExecuteShuffleLogic() 
        {
            // 直接轉發給你原版這份寫得最好、帶參數的版本，傳入 null 作為安全回退
            ExecuteShuffleLogicWithReady(null); 
        }

        // =========================================================================
        // 同步動態洗牌分隊 + 官方原生隊名穩定版 (不自訂隊名，絕不崩潰)
        // =========================================================================
        // ▼ 加入 forceStart 參數，預設為 false (完全不影響原本玩家的 .r 呼叫)
        public void ExecuteShuffleLogicWithReady(CCSPlayerController? readyPlayer, bool forceStart = false) 
        {
            int savedUserId = (readyPlayer is { IsValid: true }) ? (int)(readyPlayer.UserId ?? -1) : -1;

            lock (_shuffleLock)
            {
                if (!isShufflePending) return;

                // 【0-GC 優化】：預先配置容量 (16)，移除陣列擴容配置並以 0 GC 方式排除教練
                List<CCSPlayerController> activePlayers = new(16);
                foreach (var p in Utilities.GetPlayers())
                {
                    if (p is { IsValid: true, IsBot: false } &&
                        (p.TeamNum == 2 || p.TeamNum == 3) &&
                        !matchzyTeam1.coach.Contains(p) &&
                        !matchzyTeam2.coach.Contains(p))
                    {
                        activePlayers.Add(p);
                    }
                }

                if (activePlayers.Count < 2) 
                {
                    Log("[Shuffle] 選手人數不足，無法執行隨機分隊。");
                    isShufflePending = false; 
                    
                    // ▼▼▼ 修正 2：只認 forceStart 標籤，完美分離 .start 與 .r ▼▼▼
                    if (forceStart) 
                    {
                        StartMatchCountdown(); // 管理員 .start 人數不足照樣強制開賽
                    }
                    else if (savedUserId != -1) 
                    {
                        var originalPlayer = Utilities.GetPlayerFromUserid(savedUserId);
                        if (originalPlayer is { IsValid: true }) OnPlayerReady(originalPlayer, null); // 玩家 .r 維持原樣
                    }
                    // ▲▲▲ ▲▲▲ ▲▲▲
                    return;
                }

                // Fisher-Yates 洗牌演算法 (改用 Random.Shared 免除 new Random() 堆積配置)
                int n = activePlayers.Count;
                while (n > 1) 
                {
                    n--;
                    int k = Random.Shared.Next(n + 1);
                    (activePlayers[k], activePlayers[n]) = (activePlayers[n], activePlayers[k]);
                }

                // 【型態安全修正】：設定 CsTeam 列舉 + CommitSuicide() 自殺換隊機制
                int half = activePlayers.Count / 2;
                for (int i = 0; i < activePlayers.Count; i++) 
                {
                    var player = activePlayers[i];
                    if (player is not { IsValid: true }) continue;

                    // 1. 直接宣告為標準的 CsTeam 列舉型態，絕不使用 int 混淆
                    CsTeam targetTeam = (i < half) ? CsTeam.CounterTerrorist : CsTeam.Terrorist;

                    // 2. 判斷目前的隊伍是否與目標隊伍不符 (注意：比對時將 targetTeam 轉成 int 比對 TeamNum)
                    if (player.TeamNum != (byte)targetTeam)
                    {
                        // 3. 【核心修正】改用 MatchZy 內建的 SwitchPlayerTeam
                        // 強制在下一個伺服器影格瞬間刷新玩家陣營，徹底消滅 1 秒後的抓名時間差
                        SwitchPlayerTeam(player, targetTeam); 
                    }
                }

                // 延遲 1.0 秒：讓 CS2 底層引擎完成非同步網絡封包對齊
                AddTimer(1.0f, () => {
                    // 如果是強制開賽 (forceStart)，則無視準備人數放行開賽 ▼▼▼
                    if (matchStarted || (!forceStart && playerReadyStatus.Count == 0)) return;
                    
                    Server.PrintToChatAll($"{chatPrefix} {ChatColors.Lime}隨 機 分 隊 完 成！隊 伍 已 鎖 定");
                    Log("[Shuffle] 洗牌同步完成");
                    // 在執行完所有的 ChangeTeam 指令之後
                    UpdatePlayersMap(); // 刷新 MatchZy 全域玩家隊伍分佈圖快取
                    
                    // 【核心修正點】：不要在這裡秒開，也不要把標記關掉！
                    // 直接去呼叫倒數方法，讓 StartMatchCountdown 內部的 isShufflePending 防護盾去決定秒開、不重生
                    StartMatchCountdown(); 
                });
            } // 結束 lock (_shuffleLock)
        } // 結束 ExecuteShuffleLogicWithReady 方法

        // =========================================================================
        // ▼▼▼ 新增：刀局選邊限時與防呆系統 (支援 config.cfg 讀取) ▼▼▼
        // =========================================================================
        [ConsoleCommand("matchzy_side_selection_time", "設定刀局選邊限時 (秒)")]
        public void OnSideSelectionTimeCommand(CCSPlayerController? player, CommandInfo? command)
        {
            if (player != null && !IsPlayerAdmin(player)) return;
            if (command != null && command.ArgCount >= 2 && int.TryParse(command.ArgByIndex(1), out int time))
            {
                sideSelectionTimeLimit = time;
                if (player != null) ReplyToUserCommand(player, $"選邊限時已更改為 {time} 秒");
            }
        }

        [ConsoleCommand("matchzy_side_selection_reminder", "設定刀局選邊提示間隔 (秒)")]
        public void OnSideSelectionReminderCommand(CCSPlayerController? player, CommandInfo? command)
        {
            if (player != null && !IsPlayerAdmin(player)) return;
            if (command != null && command.ArgCount >= 2 && int.TryParse(command.ArgByIndex(1), out int interval))
            {
                sideSelectionReminder = interval;
                if (player != null) ReplyToUserCommand(player, $"選邊提示間隔已更改為 {interval} 秒");
            }
        }

        public void StartSideSelectionTimer()
        {
            CancelSideSelectionTimer(); 
            
            if (sideSelectionMessageTimer != null)
            {
                sideSelectionMessageTimer.Kill();
                sideSelectionMessageTimer = null;
            }
            
            sideSelectionRemainingSeconds = sideSelectionTimeLimit;

            // ▼▼▼ 【精緻化修正 1】：在計時器啟動的「第 0 秒」立刻精準渲染滿秒數，並將字串提取至迴圈外 ▼▼▼
            string initWinnerMsg = $"勝 者 輸 入 .CT 或 .T 選 邊 : {sideSelectionRemainingSeconds} 秒";
            string initWaitMsg = $"等 待 對 方 選 邊...倒 數 : {sideSelectionRemainingSeconds} 秒";
            foreach (var p in Utilities.GetPlayers())
            {
                if (p is { IsValid: true, IsBot: false })
                {
                    if (p.TeamNum == knifeWinner)
                    {
                        p.PrintToCenter(initWinnerMsg);
                    }
                    else if (p.TeamNum == 2 || p.TeamNum == 3)
                    {
                        p.PrintToCenter(initWaitMsg);
                    }
                }
            }
            // ▲▲▲ ▲▲▲ ▲▲▲

            sideSelectionTimer = AddTimer(1.0f, () =>
            {
                // 狀態防呆
                if (!isSideSelectionPhase || isMatchLive)
                {
                    CancelSideSelectionTimer();
                    return;
                }

                // 先扣秒數，再印接下來的秒數
                sideSelectionRemainingSeconds--;

                // ==========================================
                // 1. 聊天室文字廣播
                // ==========================================
                if (sideSelectionRemainingSeconds > 0 && sideSelectionRemainingSeconds % sideSelectionReminder == 0)
                {
                    string pendingMessage = Localizer["matchzy.knife.sidedecisionpending", knifeWinnerName];
                    Server.PrintToChatAll($"{chatPrefix} {pendingMessage} {ChatColors.Default} {ChatColors.Red}{sideSelectionRemainingSeconds}{ChatColors.Default} 秒");
                }

                // ==========================================
                // 2. HUD 畫面正中央提示（字串提取至迴圈外，免除重複配置）
                // ==========================================
                if (sideSelectionRemainingSeconds > 0)
                {
                    string tickWinnerMsg = $"勝 者 輸 入 .CT 或 .T 選 邊 : {sideSelectionRemainingSeconds} 秒";
                    string tickWaitMsg = $"等 待 對 方 選 邊...倒 數 : {sideSelectionRemainingSeconds} 秒";
                    foreach (var p in Utilities.GetPlayers())
                    {
                        if (p is { IsValid: true, IsBot: false })
                        {
                            if (p.TeamNum == knifeWinner)
                            {
                                p.PrintToCenter(tickWinnerMsg);
                            }
                            else if (p.TeamNum == 2 || p.TeamNum == 3)
                            {
                                p.PrintToCenter(tickWaitMsg);
                            }
                        }
                    }
                }
               // ==========================================
                // 3. 超時邏輯：時間歸零，抓出勝方代表自動執行 .stay 或 .switch
                // ==========================================
                if (sideSelectionRemainingSeconds <= 0)
                {
                    CancelSideSelectionTimer();

                    // 找出刀局獲勝方 (knifeWinner) 的任一位場上選手作為代表，避免傳入 null 被 OnTeamStay/OnTeamSwitch 擋掉
                    CCSPlayerController? winnerPlayer = null;
                    foreach (var p in Utilities.GetPlayers())
                    {
                        if (p is { IsValid: true, IsBot: false } && p.TeamNum == knifeWinner &&
                            !matchzyTeam1.coach.Contains(p) && !matchzyTeam2.coach.Contains(p))
                        {
                            winnerPlayer = p;
                            break;
                        }
                    }

                    // 備援：若勝方剛好只有 Bot，則抓取任一勝方有效實體
                    if (winnerPlayer == null)
                    {
                        foreach (var p in Utilities.GetPlayers())
                        {
                            if (p is { IsValid: true } && p.TeamNum == knifeWinner)
                            {
                                winnerPlayer = p;
                                break;
                            }
                        }
                    }
                    
                    // 產生 0 或 1 的隨機亂數 (0-GC Random.Shared)
                    int randomChoice = Random.Shared.Next(0, 2); 
                    
                    if (randomChoice == 0)
                    {
                        Server.PrintToChatAll($"{chatPrefix} 選 邊 逾 時，系 統 隨 機 決 定：{ChatColors.Lime}保 留 原 陣 營");
                        foreach (var p in Utilities.GetPlayers())
                        {
                            if (p is { IsValid: true, IsBot: false })
                            {
                                p.PrintToCenter("選 邊 逾 時，系 統 隨 機 決 定：保 留 原 陣 營");
                            }
                        }

                        OnTeamStay(winnerPlayer, null);

                        // 終極防呆：若場上完全沒有勝方玩家導致未開賽，強制啟動正賽
                        if (isSideSelectionPhase)
                        {
                            isSideSelectionPhase = false;
                            StartLive();
                        }
                    }
                    else
                    {
                        Server.PrintToChatAll($"{chatPrefix} 選 邊 逾 時，系 統 隨 機 決 定：{ChatColors.Orange}交 換 陣 營");
                        foreach (var p in Utilities.GetPlayers())
                        {
                            if (p is { IsValid: true, IsBot: false })
                            {
                                p.PrintToCenter("選 邊 逾 時，系 統 隨 機 決 定：交 換 陣 營");
                            }
                        }

                        OnTeamSwitch(winnerPlayer, null);

                        // 終極防呆：若場上完全沒有勝方玩家導致未開賽，強制啟動正賽
                        if (isSideSelectionPhase)
                        {
                            isSideSelectionPhase = false;
                            StartLive();
                        }
                    }
                }
            }, TimerFlags.REPEAT);
        }
        public void CancelSideSelectionTimer()
        {
            if (sideSelectionTimer != null)
            {
                sideSelectionTimer.Kill();
                sideSelectionTimer = null;
            }
        }

        [ConsoleCommand("css_hp", "查詢對擊殺者的傷害統計")]
        [CommandHelper(whoCanExecute: CommandUsage.CLIENT_ONLY)]
        public void OnHpCommand(CCSPlayerController? player, CommandInfo? command)
        {
            if (player is { IsValid: true })
            {
                // 核心防護：如果是 BO1/BO3 正式比賽，直接安靜結束，不顯示任何訊息
                if (isMatchSetup) return;

                // 熱身階段或比賽尚未開始，也不顯示
                if (!matchStarted || isWarmup) return;

                // 呼叫我們在 DamageInfo_2.cs 寫好的單人查詢邏輯
                ShowSinglePlayerDamage(player);
            }
        }

    } // 結束 class MatchZy
} // 結束 namespace MatchZy
