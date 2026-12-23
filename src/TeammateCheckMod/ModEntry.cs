using System;
using System.Collections.Generic;
using System.Reflection;
using CesiumLoader.SDK.Configuration;
using CesiumLoader.SDK.Inputs;
using CesiumLoader.SDK.Mods;
using GameLogic;
using Tools;
using UI;
using UnityEngine;

namespace TeammateCheckMod
{
    public static class ModEntry
    {
        public static void Main()
        {
            ModBase.Run(new TeammateCheckController());
        }
    }

    /// <summary>
    /// 对队友进行大调查（CesiumLoader 版）。
    ///
    /// 第一件事：解除名片的「隐藏」。
    /// 游戏里「隐藏资料 / 隐藏战绩」是账号上的两个开关（ShowPlayer.IsShowData、
    /// ShowPlayer.IsShowFight），由服务端保存；别人打开你的名片时，服务端仍然把
    /// 整份 ShowPlayerInfo（含统计与战绩列表）发给客户端，客户端在
    /// UI.AccountInfoWindow 里按 IsSelf || isShowX 决定要不要渲染，隐藏时只显示
    /// 一句「对方已隐藏」的提示。本模组不改游戏文件、也不伪造数据：只在打开别人的
    /// 名片时把 PlayerCareer.isShowData / isShowFight 临时置为 true 并重刷界面，
    /// 关掉后按原值还原。自己的名片（IsSelf）一律不碰。
    ///
    /// 第二件事：开局查「谁和谁常一起玩」。
    /// 5154（看名片）返回的 Record[] 只有名次/英雄，没有队友；同场玩家的 UID 在
    /// 5155（单场详情）的 PlayerFightData.PlayerId 里。所以对当前房间每个人各查
    /// 一次名片拿最近 N 局的 Index，再逐局查详情，按「同一局（Time+MapType）」把
    /// 参与者归并起来，最后两两统计同场次数：近 N 局里同场 ≥ minTogether 次即判
    /// 疑似组队；选人页面画在右下角的小浮窗里，开局后改为头像左侧的小图标（悬停看组），同时写进日志。
    /// 查询走裸 RPC / AccountLogic.RequestGetPlayerFightRecordC2S，不会弹名片窗口；
    /// 每个玩家的结果缓存 30 分钟，换一局只补查新面孔。
    /// </summary>
    public sealed class TeammateCheckController : ModBase
    {
        private const double PollSeconds = 0.2;

        /// <summary>UIManager 里缓存的名片窗口；null 表示从没打开过。</summary>
        private static readonly FieldInfo WindowField =
            typeof(UIManager).GetField("_cachedAccountInfoWindow", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>名片窗口当前展示的 PlayerCareer。</summary>
        private static readonly FieldInfo CareerField =
            typeof(AccountInfoWindow).GetField("playerCareer", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>private void RefreshStatisticalData()：统计页渲染。</summary>
        private static readonly MethodInfo RefreshStatMethod =
            typeof(AccountInfoWindow).GetMethod("RefreshStatisticalData", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>private void RefreshFightRecord(List&lt;BattleShortRecord&gt;)：战绩页渲染。</summary>
        private static readonly MethodInfo RefreshFightMethod =
            typeof(AccountInfoWindow).GetMethod("RefreshFightRecord", BindingFlags.Instance | BindingFlags.NonPublic);

        private bool _enabled = true;
        private bool _showPanel = true;
        private bool _showWaitPanel = true;        // 房间等待页（及其他非战斗界面）是否允许显示面板
        private bool _showSelectPanel = true;      // 房间选人页（RoomHero）是否允许显示面板
        private bool _showBattlePanel = false;     // 局内（战斗/结算）是否允许显示面板
        private bool _hotkeyPanelOnly = false;     // true = 热键只切换面板，不影响局内头像旁图标
        private bool _battlePanelAutoHide = false; // 进局内先自动隐藏面板（按热键可呼出）
        private bool _battleAutoHidden;            // 本局被 battlePanelAutoHide 自动遮住了面板
        private bool _wasInBattle;                 // 上一帧是否在局内（检测进出局内的边沿）
        private bool _lastSceneAllowed;            // 上一帧的场景允许状态；变化时强制重算面板
        private int _minTogether = 3;
        private int _maxRecords = 20;
        private KeyCode _toggleKey = KeyCode.F9;
        private bool _toggleHeld;

        private double _nextPoll;
        private bool _warnedLayout;
        private bool _warnedNoData;

        private long _appliedPlayerId;
        private PlayerCareer _appliedCareer;
        private bool _savedShowData;
        private bool _savedShowFight;

        private ProfileRpcGuard _rpcGuard;
        private TeamScanner _scanner;
        private ModPanels _panel;
        private BattleBadges _badges;
        private Dictionary<long, string> _badgeLines = new Dictionary<long, string>();
        private string _panelState;
        private string _loggedSignature;

        public override string Name { get { return "对队友进行大调查"; } }
        public override string Version { get { return "1.4.0"; } }
        public override string Author { get { return "TenkinMori"; } }
        public override string Description
        {
            get { return "别人隐藏的资料和战绩照样摊开看；开局还会静默比对当前房间每个人的近期战绩，把疑似组队的人合并成一组列出，局内在头像旁标出。等待页/选人页/局内面板可分别控制。"; }
        }

        public override void OnInitialize()
        {
            ReadConfig(true);
            _rpcGuard = new ProfileRpcGuard(Log.Warn);
            _rpcGuard.EnsureInstalled();
            CreateScanner();

            Log.Info("配置: enabled=" + _enabled
                + "，minTogether=" + _minTogether
                + "，maxRecords=" + _maxRecords
                + "，showPanel=" + _showPanel
                + "，showWaitPanel=" + _showWaitPanel
                + "，showSelectPanel=" + _showSelectPanel
                + "，showBattlePanel=" + _showBattlePanel
                + "，hotkeyPanelOnly=" + _hotkeyPanelOnly
                + "，battlePanelAutoHide=" + _battlePanelAutoHide
                + "，toggleKey=" + _toggleKey);
            Log.Info("字段: 名片窗口=" + (WindowField != null)
                + "，名片数据=" + (CareerField != null)
                + "，统计刷新=" + (RefreshStatMethod != null)
                + "，战绩刷新=" + (RefreshFightMethod != null));

            if (WindowField == null || CareerField == null) WarnLayout();
        }

        public override void OnConfigChanged()
        {
            ReadConfig(false);
            CreateScanner();
            if (!_enabled)
            {
                Restore();
                _panel.HideAll();
                _battleAutoHidden = false;
                _wasInBattle = false;
            }
            else
            {
                // 热重载后按当前场景重算自动隐藏与场景抑制，避免旧标志/旧配置把面板多遮一整个局。
                bool inBattle = IsInBattle();
                _wasInBattle = inBattle;
                _battleAutoHidden = inBattle && _battlePanelAutoHide && _showBattlePanel;
                bool allowed = IsPanelSceneAllowed();
                _lastSceneAllowed = allowed;
                _panel.SetSuppressed(CardWindowOpen() || !allowed || _battleAutoHidden);
            }
            Log.Info("配置已更新: enabled=" + _enabled
                + "，minTogether=" + _minTogether
                + "，maxRecords=" + _maxRecords
                + "，showPanel=" + _showPanel
                + "，showWaitPanel=" + _showWaitPanel
                + "，showSelectPanel=" + _showSelectPanel
                + "，showBattlePanel=" + _showBattlePanel
                + "，hotkeyPanelOnly=" + _hotkeyPanelOnly
                + "，battlePanelAutoHide=" + _battlePanelAutoHide
                + "，toggleKey=" + _toggleKey);
        }

        public override void OnUnload()
        {
            Restore();
            if (_panel != null) _panel.HideAll();
            if (_badges != null) _badges.Dispose();
            if (_scanner != null) _scanner.ClearLobby();
            if (_rpcGuard != null) _rpcGuard.Restore();
        }

        public override void OnUpdate()
        {
            // 局内进出边沿：每一局按配置重新设定面板状态（上一局热键切换的状态不延续）。
            try { TickBattleGate(); }
            catch (Exception e) { Log.Warn("局内面板状态切换失败: " + e.Message); }

            // 热键每帧查（不能放进 0.2s 节流里，否则按一下可能整段被跳过）。
            try { TickHotkey(); }
            catch (Exception e) { Log.Warn("热键检查失败: " + e.Message); }

            // 与 TeamScanner.Now 同一时间基准（DateTime.UtcNow.Ticks * 1e-7），
            // 不能再用 TimeOfDay：那个每天归零，跨午夜会把间隔算成负数。
            double now = DateTime.UtcNow.Ticks * 1e-7;

            // 局内头像旁的小图标：自己节流（布局 0.15s、悬停 0.05s），不放进 0.2s 巡检里。
            try { TickBadges(now); }
            catch (Exception e) { Log.Warn("局内组队图标失败: " + e.Message); }

            if (now < _nextPoll) return;
            _nextPoll = now + PollSeconds;

            if (_rpcGuard != null) _rpcGuard.EnsureInstalled();

            try { TickCard(); }
            catch (Exception e) { Log.Warn("名片巡检失败: " + e.Message); }

            try { TickScan(now); }
            catch (Exception e) { Log.Warn("组队扫描失败: " + e.Message); }
        }

        /// <summary>
        /// 快捷键总开关：一次隐藏/显示所有自绘面板（疑似组队 + 成员列表）。
        /// 用 IsKeyHeld 自己算下降沿，不依赖 IsKeyPressed —— 后者等价 GetKeyDown，
        /// 掉一帧就丢（ExtremeDifficultyMod 踩过这个坑）。
        /// </summary>
        private void TickHotkey()
        {
            if (_panel == null) return;

            bool held = _toggleKey != KeyCode.None
                && InputService.IsAvailable
                && InputService.IsKeyHeld(_toggleKey);
            bool edge = held && !_toggleHeld;
            _toggleHeld = held;

            if (!edge) return;
            if (InputService.IsKeyboardCaptured) return;   // 正在打字就别抢键

            // 局内自动隐藏状态下的第一次按热键：只是把被自动遮住的面板呼出来（不让 Wanted 被翻成 false）。
            if (_battleAutoHidden)
            {
                _battleAutoHidden = false;
                _panel.SetWanted(true);
                _panel.SetSuppressed(CardWindowOpen() || !IsPanelSceneAllowed());
                Log.Info("面板已显示（" + _toggleKey + " 再按一次隐藏）。");
                return;
            }

            bool wanted = !_panel.Wanted;
            _panel.SetWanted(wanted);
            Log.Info(wanted
                ? "面板已显示（" + _toggleKey + " 再按一次隐藏）。"
                : "面板已隐藏（" + _toggleKey + " 再按一次显示）。");
        }

        /// <summary>
        /// 局内进出边沿：每次进入/离开局内都把 _panel.Wanted 重置为配置里的 showPanel，
        /// 这样上一局按热键切换的面板开关不会带到下一局（下一局依旧按配置项显隐）。
        /// 进入局内且开了 battlePanelAutoHide 时，先把面板自动遮挡住
        /// （_battleAutoHidden=true，只遮面板，不影响头像旁图标）。
        /// </summary>
        private void TickBattleGate()
        {
            if (!_enabled) { _battleAutoHidden = false; _wasInBattle = false; return; }

            bool inBattle = IsInBattle();
            if (inBattle == _wasInBattle) return;
            _wasInBattle = inBattle;

            if (_panel != null) _panel.SetWanted(_showPanel);   // 每局按配置重置开关
            _battleAutoHidden = inBattle && _battlePanelAutoHide && _showBattlePanel;
        }

        // ---------------------------------------------------------------- 名片

        private void TickCard()
        {
            if (!_enabled) { Restore(); return; }
            if (WindowField == null || CareerField == null) return;

            AccountInfoWindow window;
            PlayerCareer career;
            if (!TryGetOpenCareer(out window, out career) || career.playerId == 0L)
            {
                Restore();
                return;
            }

            // 自己的名片不动：隐藏开关的语义要保持原样。
            if (IsSelf(career.playerId))
            {
                Restore();
                return;
            }

            if (_appliedCareer != null && career.playerId != _appliedPlayerId)
            {
                // 同一份 PlayerCareer 被新玩家的 GetShowPlayerS2C 覆盖了：旧的还原点作废，
                // 不能把上一个人的开关值写给下一个人。
                _appliedCareer = null;
                _appliedPlayerId = 0L;
            }

            if (_appliedPlayerId == career.playerId) return;   // 这张名片已经处理过

            bool hasStats = career.statistics != null;
            bool hasRecords = career.Records != null;
            if (!hasStats && !hasRecords)
            {
                if (!_warnedNoData)
                {
                    _warnedNoData = true;
                    Log.Info("名片：对方隐藏了资料/战绩，但服务端没有下发数据（statistics=null，Records=null），本地无从展开。");
                }
                return;
            }

            _warnedNoData = false;
            _appliedPlayerId = career.playerId;
            _appliedCareer = career;
            _savedShowData = career.isShowData;
            _savedShowFight = career.isShowFight;

            if (hasStats) career.isShowData = true;
            if (hasRecords) career.isShowFight = true;

            bool statOk = hasStats && RefreshStat(window);
            bool fightOk = hasRecords && RefreshFight(window, career);
            if (!statOk && !fightOk) WarnLayout();

            Log.Info("名片：已强制展开对方隐藏内容（统计=" + (hasStats ? "有" : "无")
                + "，战绩=" + (hasRecords ? career.Records.Count + " 条" : "无")
                + "，刷新=" + statOk + "/" + fightOk + "）");
        }

        /// <summary>窗口正在显示，且能取到它当前展示的 PlayerCareer。</summary>
        private bool TryGetOpenCareer(out AccountInfoWindow window, out PlayerCareer career)
        {
            window = null;
            career = null;
            try
            {
                if (!SimpleSingletonProvider<UIManager>.hasInstance) return false;

                UIManager ui = SimpleSingletonProvider<UIManager>.inst;
                if (ui == null) return false;

                // 只读缓存，不碰 UIManager.AccountInfo（那个属性会懒构造窗口）。
                window = WindowField.GetValue(ui) as AccountInfoWindow;
                if (window == null || !window.isShowing) { window = null; return false; }

                career = CareerField.GetValue(window) as PlayerCareer;
                return career != null;
            }
            catch
            {
                window = null;
                career = null;
                return false;
            }
        }

        /// <summary>名片窗口是否正开着——开着时暂停扫描，免得两边抢 playerCareer。</summary>
        private bool CardWindowOpen()
        {
            try
            {
                if (WindowField == null || !SimpleSingletonProvider<UIManager>.hasInstance) return false;
                UIManager ui = SimpleSingletonProvider<UIManager>.inst;
                if (ui == null) return false;
                AccountInfoWindow window = WindowField.GetValue(ui) as AccountInfoWindow;
                return window != null && window.isShowing;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSelf(long playerId)
        {
            try
            {
                GameLogicManager logic = SimpleSingletonProvider<GameLogicManager>.inst;
                if (logic == null || logic.account == null) return true;
                return logic.account.IsSelf(playerId);
            }
            catch
            {
                return true;    // 判断不了就当是自己，宁可不改
            }
        }

        /// <summary>名片关掉/换人/自己被查看时，把之前改过的两个开关还原。</summary>
        private void Restore()
        {
            PlayerCareer career = _appliedCareer;
            if (career == null) return;

            _appliedCareer = null;
            _appliedPlayerId = 0L;

            try
            {
                // 游戏已经用新的 GetShowPlayerS2C 覆盖过（两个标志都是 false）时不要往回写，
                // 否则会把别的玩家刚刷新的状态改错。
                if (!career.isShowData && !career.isShowFight) return;

                career.isShowData = _savedShowData;
                career.isShowFight = _savedShowFight;
                Log.Info("名片已关闭：隐藏开关已还原。");
            }
            catch (Exception e)
            {
                Log.Warn("还原名片开关失败: " + e.Message);
            }
        }

        private bool RefreshStat(AccountInfoWindow window)
        {
            if (RefreshStatMethod == null) return false;
            try
            {
                RefreshStatMethod.Invoke(window, null);
                return true;
            }
            catch (Exception e)
            {
                Log.Warn("刷新统计页失败: " + Unwrap(e).Message);
                return false;
            }
        }

        private bool RefreshFight(AccountInfoWindow window, PlayerCareer career)
        {
            if (RefreshFightMethod == null) return false;
            try
            {
                RefreshFightMethod.Invoke(window, new object[] { career.Records });
                return true;
            }
            catch (Exception e)
            {
                Log.Warn("刷新战绩页失败: " + Unwrap(e).Message);
                return false;
            }
        }

        private static Exception Unwrap(Exception e)
        {
            return (e is TargetInvocationException && e.InnerException != null) ? e.InnerException : e;
        }

        // ------------------------------------------------------------ 组队扫描

        private void CreateScanner()
        {
            if (_scanner != null) _scanner.ClearLobby();
            _scanner = new TeamScanner(_maxRecords, Log.Info, Log.Warn, _rpcGuard);
            _scanner.MinTogether = _minTogether;
            _panelState = null;
            _loggedSignature = null;

            if (_panel == null)
            {
                _panel = new ModPanels(Log.Warn, Log.Info, PickMember);
                _panel.SetMemberProvider(CollectMembers);
            }
            _panel.SetWanted(_showPanel);
        }

        private void TickBadges(double now)
        {
            if (_badges == null) _badges = new BattleBadges(Log.Warn);
            // hotkeyPanelOnly=true：图标不受热键与 showPanel 影响，只要 mod 启用就显示；
            // false（默认）：与原版一致，随 _panel.Wanted（showPanel 初始值 + 热键）显隐。
            bool show = _enabled && (_hotkeyPanelOnly || (_panel != null && _panel.Wanted));
            _badges.Tick(now, show, _badgeLines);
        }

        private void TickScan(double now)
        {
            if (!_enabled)
            {
                _scanner.ClearLobby();
                _panel.HideAll();
                _badgeLines.Clear();
                return;
            }

            // 是否允许当前场景显示面板：等待页 / 选人页 / 局内分别由三个配置控制。
            // 允许状态变化时重置 _panelState，好让 PushPanel 重新评估（如从选人页进局内时
            // scanner 已不 dirty，不会自己重推）。
            bool allowed = IsPanelSceneAllowed();
            bool gateChanged = allowed != _lastSceneAllowed;
            if (gateChanged) _lastSceneAllowed = allowed;

            RoomInfo room = GetRoom();
            if (room == null || room.Players == null || room.Players.Count == 0)
            {
                if (!IsInBattle())
                {
                    _scanner.ClearLobby();
                    _panel.HideAll();
                    _badgeLines.Clear();
                }
                else
                {
                    // 局内拿不到房间数据时保留上次扫描结果与图标数据：只按当前场景设置切换面板显示。
                    _panel.SetSuppressed(CardWindowOpen() || !allowed || _battleAutoHidden);
                    if (gateChanged) OnPanelGateChanged();
                }
                return;
            }

            List<long> ids = new List<long>();
            List<string> names = new List<string>();
            for (int i = 0; i < room.Players.Count; i++)
            {
                RoomPlayer player = room.Players[i];
                if (player == null || player.serverPlayer == null) continue;
                if (player.IsBot) continue;
                if (player.Id <= 100000L) continue;      // NPC / 占位 id
                ids.Add(player.Id);
                names.Add(player.GetNick());
            }

            if (ids.Count < 2)
            {
                _scanner.ClearLobby();
                _panel.HidePairs();
                _badgeLines.Clear();
                return;
            }

            _scanner.SetLobby(ids, names);
            _scanner.Tick(now, CardWindowOpen());

            // 名片窗口开着时让开；场景是否允许由 IsPanelSceneAllowed() 决定（局内不再被无条件压掉）。
            _panel.SetSuppressed(CardWindowOpen() || !allowed || _battleAutoHidden);
            if (gateChanged) OnPanelGateChanged();

            if (!_scanner.IsDirty) return;
            _scanner.MarkClean();
            PushPanel();
        }

        /// <summary>场景允许状态变化后：清掉面板去重签名并立刻重新评估面板（显示/隐藏/换行）。</summary>
        private void OnPanelGateChanged()
        {
            _panelState = null;
            PushPanel();
        }

        private static RoomInfo GetRoom()
        {
            try
            {
                GameLogicManager logic = SimpleSingletonProvider<GameLogicManager>.inst;
                if (logic == null || logic.room == null) return null;
                if (!logic.room.IsInRoom) return null;
                return logic.room.curRoomInfo;
            }
            catch
            {
                return null;
            }
        }

        private void PushPanel()
        {
            List<TeamGroup> groups = _scanner.Groups();
            List<string> lines = new List<string>();
            Dictionary<long, string> badgeLines = new Dictionary<long, string>();
            for (int i = 0; i < groups.Count; i++)
            {
                string line = JoinNames(groups[i]) + " 疑似组队";
                if (i < 8) lines.Add(line);
                for (int j = 0; j < groups[i].Ids.Count; j++) badgeLines[groups[i].Ids[j]] = line;
            }
            _badgeLines = badgeLines;

            string signature = string.Join("|", lines);
            bool allowed = IsPanelSceneAllowed();
            // 这里只决定“内容是否有”——不看 _showPanel：实际显隐由 _panel.Wanted 控制，
            // 这样 showPanel=false 时按热键也能把内容显示出来（和配置说明一致）。
            bool hasContent = allowed && lines.Count > 0;

            // 显隐状态也要参与去重：面板被藏起来之后，即便内容没变也得重新 Show 一次。
            string state = (hasContent ? "1|" : "0|") + signature;
            if (state != _panelState)
            {
                _panelState = state;
                if (hasContent) _panel.ShowPairs("疑似组队", lines);
                else _panel.HidePairs();
            }

            // 成员列表内容变了（换人 / 名单变）就同步刷新。
            List<MemberRow> members = CollectMembers();
            if (_panel.MembersOpen) _panel.ShowMembers(members);

            // 只在扫完、且结果确实变了时落日志，避免刷屏。
            if (_scanner.ScannedPlayers < _scanner.LobbyCount) return;
            if (signature == _loggedSignature) return;
            _loggedSignature = signature;
            for (int i = 0; i < lines.Count; i++) Log.Info(lines[i]);
        }

        /// <summary>把一组人拼成「A、B、C」，已剥掉 UBB 标记。</summary>
        private static string JoinNames(TeamGroup group)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < group.Names.Count; i++)
            {
                if (i > 0) sb.Append('、');
                sb.Append(StripTags(group.Names[i]));
            }
            return sb.ToString();
        }

        /// <summary>
        /// 是否已经开局（对局进行中或结算中）。开局后右下角面板不再常驻，
        /// 改由头像旁的小图标 + 悬停提示展示。选人页面一律不算开局。
        /// </summary>
        private static bool IsInBattle()
        {
            try
            {
                if (SimpleSingletonProvider<UIManager>.hasInstance)
                {
                    UIManager ui = SimpleSingletonProvider<UIManager>.inst;
                    if (ui != null && ui.currentPanel != null && ui.currentPanel.config != null
                        && ui.currentPanel.config.PanelType == UIPanelType.RoomHero) return false;
                }
            }
            catch { }

            try
            {
                GameLogicManager logic = SimpleSingletonProvider<GameLogicManager>.inst;
                if (logic != null && logic.room != null && logic.room.roomController != null)
                {
                    RoomStateType state = logic.room.roomController.roomStateType;
                    if (state == RoomStateType.RUNNING || state == RoomStateType.SETTLEMENT) return true;
                }
            }
            catch { }

            try
            {
                if (!SimpleSingletonProvider<Core.Scene.SceneManager>.hasInstance) return false;
                return SimpleSingletonProvider<Core.Scene.SceneManager>.inst.currentType.Value == Core.Scene.SceneType.Battle;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 按场景决定是否允许显示面板：局内（战斗/结算）看 showBattlePanel；
        /// 非局内时选人页（RoomHero）看 showSelectPanel，其余（房间等待页及其他非战斗界面）看 showWaitPanel。
        /// 扫描本身不受影响，结果照样进日志。
        /// </summary>
        private bool IsPanelSceneAllowed()
        {
            if (IsInBattle()) return _showBattlePanel;
            if (IsRoomHeroPanel()) return _showSelectPanel;
            return _showWaitPanel;
        }

        /// <summary>当前是否在房间选人页（RoomHero）。读取 UIManager.currentPanel 的面板类型，异常时返回 false。</summary>
        private static bool IsRoomHeroPanel()
        {
            try
            {
                if (!SimpleSingletonProvider<UIManager>.hasInstance) return false;
                UIManager ui = SimpleSingletonProvider<UIManager>.inst;
                if (ui == null || ui.currentPanel == null || ui.currentPanel.config == null) return false;
                return ui.currentPanel.config.PanelType == UIPanelType.RoomHero;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>当前房间的真人名单（供成员列表面板用）。</summary>
        private List<MemberRow> CollectMembers()
        {
            List<MemberRow> rows = new List<MemberRow>();
            RoomInfo room = GetRoom();
            if (room == null || room.Players == null) return rows;

            for (int i = 0; i < room.Players.Count; i++)
            {
                RoomPlayer player = room.Players[i];
                if (player == null || player.serverPlayer == null) continue;
                if (player.IsBot) continue;
                if (player.Id <= 100000L) continue;

                MemberRow row = new MemberRow();
                row.Id = player.Id;
                row.Name = StripTags(player.GetNick());
                row.IsSelf = IsSelf(player.Id);
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>点了成员列表里的一行：走游戏自己的看名片路径（会弹出名片窗口）。</summary>
        private void PickMember(long playerId)
        {
            if (playerId == 0L) return;

            RoomPlayer player = FindPlayer(playerId);
            if (player == null)
            {
                Log.Warn("房间成员已不在：id=" + playerId);
                return;
            }

            try
            {
                GameLogicManager logic = SimpleSingletonProvider<GameLogicManager>.inst;
                if (logic == null || logic.account == null) return;

                // 看自己时游戏约定传 0（UICom_RoomPlayer.ShowAccountInfo 的写法）。
                long id = IsSelf(playerId) ? 0L : playerId;
                string nick = player.GetNick();
                int level = player.Level;
                string headIcon = SafeHead(player);
                (string, bool) labelData = SafeBackground(player);

                if (_rpcGuard != null) _rpcGuard.EnsureInstalled();
                logic.account.RequestGetShowPlayerC2S(id, nick, level, headIcon, labelData, null);
                Log.Info("正在查看名片：" + StripTags(nick));
            }
            catch (Exception e)
            {
                Log.Warn("打开名片失败: " + e.Message);
            }
        }

        private static RoomPlayer FindPlayer(long playerId)
        {
            RoomInfo room = GetRoom();
            if (room == null || room.Players == null) return null;
            for (int i = 0; i < room.Players.Count; i++)
            {
                RoomPlayer player = room.Players[i];
                if (player != null && player.Id == playerId) return player;
            }
            return null;
        }

        private static string SafeHead(RoomPlayer player)
        {
            try { return player.HeadURL() ?? string.Empty; }
            catch { return string.Empty; }
        }

        private static (string, bool) SafeBackground(RoomPlayer player)
        {
            try { return player.AccountBackgroundURL(); }
            catch { return (string.Empty, false); }
        }

        /// <summary>房间昵称常带 UBB 标记（[size=54][color=#E75480]…），浮窗里要剥掉。</summary>
        private static string StripTags(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('[') < 0) return text;

            System.Text.StringBuilder sb = new System.Text.StringBuilder(text.Length);
            bool inTag = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '[') { inTag = true; continue; }
                if (c == ']') { inTag = false; continue; }
                if (!inTag) sb.Append(c);
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------- 配置

        private void ReadConfig(bool firstLoad)
        {
            ModConfig cfg = Config;
            if (cfg == null) return;

            // SetDefault 只补缺失的键，已有配置不会被覆盖；说明写进 _comments，供 Toys 配置界面显示。
            // 老配置（例如只有 {"enabled": true}）会在这次加载时补齐其余键。
            bool changed = false;
            changed |= cfg.SetDefault("enabled", true, ConfigDoc.Of(
                "是否启用模组。关闭后不扫战绩、不显示面板、也不解除名片隐藏。",
                "是否啟用模組。關閉後不掃戰績、不顯示面板，也不解除名片隱藏。",
                "Whether the mod is enabled. Disabling stops scanning, hides panels and leaves profiles untouched.",
                "モジュールを有効にするか。無効にすると戦績の取得・パネル表示・名刺の解除を行いません。"));
            changed |= cfg.SetDefault("toggleKey", "F9", ConfigDoc.Of(
                "隐藏 / 显示所有面板的按键，填 Unity KeyCode 名称：F9、F8、Insert、Home、BackQuote、KeyPad1 等。写 None 可停用热键。",
                "隱藏 / 顯示所有面板的按鍵，填 Unity KeyCode 名稱：F9、F8、Insert、Home、BackQuote、KeyPad1 等。寫 None 可停用熱鍵。",
                "Key that hides / shows all panels. Use a Unity KeyCode name: F9, F8, Insert, Home, BackQuote, KeyPad1. Set None to disable.",
                "すべてのパネルを隠す / 表示するキー。Unity の KeyCode 名（F9、F8、Insert、Home、BackQuote、KeyPad1 など）。None で無効。"));
            changed |= cfg.SetDefault("showPanel", true, ConfigDoc.Of(
                "是否默认显示疑似组队面板与局内头像旁的组队图标。false 时只在日志里输出，按热键仍可唤出面板。开启 hotkeyPanelOnly 后图标不受此项与热键影响，始终显示。",
                "是否預設顯示疑似組隊面板與局內頭像旁的組隊圖示。false 時只在日誌裡輸出，按熱鍵仍可喚出面板。開啟 hotkeyPanelOnly 後圖示不受此項與熱鍵影響，始終顯示。",
                "Whether to show the suspected-team panel and the in-match avatar icons by default. When false, results go to the log and the hotkey can still reveal the panel. With hotkeyPanelOnly enabled, the icons ignore this option and the hotkey and stay visible.",
                "疑わしいチームのパネルと試合中のアイコンを最初から表示するか。false ならログのみで、ホットキーでパネルを呼び出せます。hotkeyPanelOnly をオンにすると、アイコンはこの設定とホットキーの影響を受けず常に表示されます。"));
            changed |= cfg.SetDefault("minTogether", 3, ConfigDoc.Of(
                "近 N 局里同场累计达到多少次算疑似组队（本局也算一次，范围 2-20）。连续两局同场不受此值限制。",
                "近 N 局裡同場累計達到多少次算疑似組隊（本局也算一次，範圍 2-20）。連續兩局同場不受此值限制。",
                "How many shared matches within the recent N games count as a suspected team (current match included, 2-20). Two consecutive matches always qualify.",
                "直近 N 試合で同席が何回以上なら疑わしいチームとみなすか（今回を含む、2-20）。2 試合連続の同席は常に対象。"));
            changed |= cfg.SetDefault("maxRecords", 20, ConfigDoc.Of(
                "每个玩家往回查多少局战绩（范围 1-30）。值越大越准，但请求也越多。",
                "每個玩家往回查多少局戰績（範圍 1-30）。值越大越準，但請求也越多。",
                "How many recent matches to scan per player (1-30). Higher is more accurate but sends more requests.",
                "プレイヤーごとに遡る試合数（1-30）。大きいほど正確ですがリクエストも増えます。"));
            // 旧版 selectOnly（只在 RoomHero 选人页显示）迁移到三阶段配置：
            // 先读出旧值并删除旧键；旧值 true 时按等价语义强制写 showWaitPanel=false / showSelectPanel=true /
            // showBattlePanel=false，旧值 false 时保留新键默认值 true/true/false。之后由 SaveIfDirty 落盘。
            bool hasLegacySelectOnly = cfg.Has("selectOnly");
            bool legacySelectOnly = hasLegacySelectOnly && cfg.GetBool("selectOnly", false);
            if (hasLegacySelectOnly) { cfg.Remove("selectOnly"); changed = true; }
            changed |= cfg.SetDefault("showWaitPanel", true, ConfigDoc.Of(
                "是否在房间等待页（及其他非战斗界面）显示疑似组队面板。关闭后该阶段不显示面板（扫描照跑，结果写日志）；选人页与局内分别由 showSelectPanel / showBattlePanel 控制。",
                "是否在房間等待頁（及其他非戰鬥介面）顯示疑似組隊面板。關閉後該階段不顯示面板（掃描照跑，結果寫日誌）；選人頁與局內分別由 showSelectPanel / showBattlePanel 控制。",
                "Whether to show the suspected-team panel on the room waiting screen (and other non-battle screens). Turn off to hide the panel there (scanning and logs continue); the hero-select screen and matches are controlled separately by showSelectPanel / showBattlePanel.",
                "ルーム待機画面（およびその他の非戦闘画面）で疑わしいチームのパネルを表示するか。オフにするとこの画面では非表示（スキャンとログは継続）。キャラ選択画面と試合中は showSelectPanel / showBattlePanel で個別に制御します。"));
            changed |= cfg.SetDefault("showSelectPanel", true, ConfigDoc.Of(
                "是否在房间选人页（RoomHero）显示疑似组队面板。关闭后选人页不显示面板（扫描照跑，结果写日志）；等待页与局内分别独立控制。",
                "是否在房間選人頁（RoomHero）顯示疑似組隊面板。關閉後選人頁不顯示面板（掃描照跑，結果寫日誌）；等待頁與局內分別獨立控制。",
                "Whether to show the suspected-team panel on the room hero-select screen. Turn off to hide the panel there (scanning and logs continue); the waiting screen and matches are controlled independently.",
                "ルームのキャラ選択画面（RoomHero）で疑わしいチームのパネルを表示するか。オフにするとこの画面では非表示（スキャンとログは継続）。待機画面と試合中は個別に制御します。"));
            changed |= cfg.SetDefault("showBattlePanel", false, ConfigDoc.Of(
                "是否在局内（战斗/结算）显示疑似组队面板。默认 false；开启后局内也能看到并拖动面板、点名字开名片（可用热键呼出/隐藏），不再只有头像旁的小图标。",
                "是否在局內（戰鬥/結算）顯示疑似組隊面板。預設 false；開啟後局內也能看到並拖動面板、點名字開名片（可用熱鍵呼出/隱藏），不再只有頭像旁的小圖示。",
                "Whether to show the suspected-team panel in battle / settlement. Default false; when on the panel is usable in-match too (hotkey can show/hide it), not just the avatar icons.",
                "試合中（戦闘/精算）でも疑わしいチームのパネルを表示するか。既定は false。オンにすると試合中もパネルを表示でき（ホットキーで表示/非表示）、アバター横のアイコンだけではなくなります。"));
            changed |= cfg.SetDefault("hotkeyPanelOnly", false, ConfigDoc.Of(
                "开启后热键只隐藏/显示疑似组队面板，不影响局内头像旁的组队图标；即使 showPanel=false，图标也照常显示（只受 enabled 总开关控制）。关闭（默认）时和以前一样：图标随 showPanel 初始值显示，并和面板一起受热键切换。",
                "開啟後熱鍵只隱藏/顯示疑似組隊面板，不影響局內頭像旁的組隊圖示；即使 showPanel=false，圖示也照常顯示（只受 enabled 總開關控制）。關閉（預設）時和以前一樣：圖示隨 showPanel 初始值顯示，並和面板一起受熱鍵切換。",
                "When on, the hotkey only hides/shows the suspected-team panel and does not affect the in-match avatar icons; the icons stay visible even when showPanel=false (controlled only by enabled). When off (default), behavior is as before: icons follow showPanel and toggle with the hotkey together with the panel.",
                "オンにするとホットキーは疑わしいチームのパネルだけを表示/非表示にし、試合中のアバター横アイコンには影響しません。showPanel=false でもアイコンは表示されます（enabled のみで制御）。オフ（既定）は従来どおり、アイコンは showPanel に従い、パネルと一緒にホットキーで切り替わります。"));
            changed |= cfg.SetDefault("battlePanelAutoHide", false, ConfigDoc.Of(
                "开启后进入局内时先自动隐藏疑似组队面板，可按热键重新呼出（需 showBattlePanel=true；不影响头像旁的组队图标）。默认 false：进局内直接显示面板。每局进场都会按此重置。",
                "開啟後進入局內時先自動隱藏疑似組隊面板，可按熱鍵重新呼出（需 showBattlePanel=true；不影響頭像旁的組隊圖示）。預設 false：進局内直接顯示面板。每局進場都會按此重置。",
                "When on, the suspected-team panel is auto-hidden when a match starts (press the hotkey to bring it back; requires showBattlePanel=true; avatar icons are unaffected). Default false: show the panel immediately in-match. Reset every match.",
                "オンにすると試合開始時に疑わしいチームのパネルを自動で隠します（ホットキーで再表示可能。showBattlePanel=true が必要。アバター横アイコンには影響しません）。既定 false は試合中にそのまま表示します。試合ごとにリセットされます。"));
            if (legacySelectOnly)
            {
                // 旧 selectOnly=true 的等价语义：选人页显示、等待页不显示、局内只显示头像旁图标。
                cfg.Set("showWaitPanel", false);
                cfg.Set("showSelectPanel", true);
                cfg.Set("showBattlePanel", false);
                changed = true;
            }
            if (changed || firstLoad) cfg.SaveIfDirty();

            _enabled = cfg.GetBool("enabled", true);
            _showPanel = cfg.GetBool("showPanel", true);
            _showWaitPanel = cfg.GetBool("showWaitPanel", true);
            _showSelectPanel = cfg.GetBool("showSelectPanel", true);
            _showBattlePanel = cfg.GetBool("showBattlePanel", false);
            _hotkeyPanelOnly = cfg.GetBool("hotkeyPanelOnly", false);
            _battlePanelAutoHide = cfg.GetBool("battlePanelAutoHide", false);
            _minTogether = Math.Max(2, Math.Min(20, cfg.GetInt("minTogether", 3)));
            _maxRecords = Math.Max(1, Math.Min(30, cfg.GetInt("maxRecords", 20)));
            _toggleKey = ParseKey(cfg.GetString("toggleKey", "F9"), KeyCode.F9);
            _toggleHeld = false;
        }

        private void WarnLayout()
        {
            if (_warnedLayout) return;
            _warnedLayout = true;
            Log.Warn("游戏程序集布局变了（找不到名片窗口/名片数据的字段或刷新方法），本模组不会生效；"
                + "需要按新版本重新确认字段名与私有方法名。");
        }

        /// <summary>配置里的键名按 KeyCode 解析，写错就退回默认键。</summary>
        private static KeyCode ParseKey(string name, KeyCode fallback)
        {
            if (string.IsNullOrEmpty(name)) return fallback;

            KeyCode key;
            if (Enum.TryParse(name.Trim(), true, out key) && key != KeyCode.None) return key;
            return fallback;
        }
    }
}
