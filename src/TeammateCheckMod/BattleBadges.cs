using System;
using System.Collections.Generic;
using System.Reflection;
using CesiumLoader.SDK.Runtime;
using FairyGUI;
using GameLogic;
using Tools;
using UI;
using UnityEngine;

namespace TeammateCheckMod
{
    /// <summary>
    /// 局内头像旁的「疑似组队」小图标。
    ///
    /// 照搬「工具箱玩家标识」（ToysBadgeMod.BadgeOverlay）的做法：
    ///   - 在 UIBattleInfoPanel → com_BattlePlayer → com_Container 的四个玩家槽上各挂一个
    ///     不可触摸的小 GComponent，放在头像左侧、与头像垂直居中；
    ///   - 头像位置取「静止状态」的那个槽（动画中的槽会转/缩放，用它定位会抖）；
    ///   - 图标本身 touchable = false，不挡游戏点击；悬停靠轮询鼠标坐标做命中判定，
    ///     命中就在 GRoot 上弹一个提示框，内容就是这个人所在的那一组疑似组队。
    ///
    /// 和工具箱图标共存：同一个槽上如果已经有可见的 ToysBadgeMod.Badge，
    /// 就把本图标再往左挪一个身位；左边放不下（贴屏幕边了）就放到工具箱图标正下方。
    ///
    /// 图标用游戏内头像资源 UT_Item_PlayerPhoto_70046（随包体 StreamingAssets 下发），
    /// 走游戏自己的 UI.TextureLoader 加载，按工具箱圆形头像图标的样式裁成圆形，不随模组打包图片。
    /// </summary>
    internal sealed class BattleBadges
    {
        private const double TickIntervalSeconds = 0.15;
        private const double HoverIntervalSeconds = 0.05;
        private const double PanelSearchIntervalSeconds = 0.5;
        private const int MaxWalkDepth = 12;

        private const string IconAssetKey = "UT_Item_PlayerPhoto_70046";

        // 圆形头像样式，与工具箱图标的 ModLab 变体（BadgeOverlay.LayoutModLabVisual）同一套比例与配色。
        private static readonly Color RimColor = new Color(248f / 255f, 250f / 255f, 1f, 0.88f);
        private static readonly Color IconBgColor = Color.black;
        private const string ToysBadgeName = "ToysBadgeMod.Badge";

        /// <summary>与工具箱图标的默认尺寸、间距一致。</summary>
        private const float IconSize = 26f;
        private const float Gap = 4f;
        private const float EdgeMargin = 4f;

        // 提示框：配色、字号与右下角的「疑似组队」面板一致。
        private const int TipSortingOrder = 30001;
        private const int TipTitleSize = 19;
        private const int TipBodySize = 17;
        private const float TipPadX = 12f;
        private const float TipPadY = 9f;
        private const float TipLineGap = 4f;
        private const float TipGap = 8f;

        private static readonly Color TipFillColor = new Color(0.04f, 0.07f, 0.12f, 0.94f);
        private static readonly Color TipBorderColor = new Color(1f, 1f, 1f, 0.28f);
        private static readonly Color TipTitleColor = new Color(0.72f, 0.92f, 1f);
        private static readonly Color TipBodyColor = new Color(0.95f, 0.97f, 1f);

        private sealed class SlotBadge
        {
            public UIBattleInfo_Button_PlayerInfo Slot;
            public GComponent Box;
            public UI.TextureLoader Icon;
            public GComponent Clip;
            public long PlayerId;
            public string Line;
        }

        private readonly Action<string> _warn;
        private readonly SlotBadge[] _slots = new SlotBadge[4];
        private UIBattleInfoPanel _panel;
        private double _nextTickAt;
        private double _nextHoverAt;
        private double _nextPanelSearchAt;
        private bool _warned;

        private bool _hasRestHeadRect;
        private float _restHeadX;
        private float _restHeadY;
        private float _restHeadH;

        private GComponent _tipBox;
        private GGraph _tipBorder;
        private GGraph _tipBg;
        private GTextField _tipTitle;
        private GTextField _tipBody;
        private string _tipLine;

        private static bool _mouseProbed;
        private static PropertyInfo _mousePosProp;
        private static Func<Vector3> _mouseGetter;

        public BattleBadges(Action<string> warn)
        {
            _warn = warn;
        }

        /// <summary>
        /// 每帧调用（内部自己节流）。lines：玩家 id → 他所在那组的文字（「A、B 疑似组队」）；
        /// show=false 时全部藏起来（模组关闭 / 热键隐藏）。
        /// </summary>
        public void Tick(double now, bool show, Dictionary<long, string> lines)
        {
            if (!show || lines == null || lines.Count == 0)
            {
                HideAll();
                HideTip();
                return;
            }

            if (now >= _nextTickAt)
            {
                _nextTickAt = now + TickIntervalSeconds;
                RefreshLayout(now, lines);
            }

            if (now >= _nextHoverAt)
            {
                _nextHoverAt = now + HoverIntervalSeconds;
                UpdateHover();
            }
        }

        public void Dispose()
        {
            HideTip();
            DisposeTip();
            ResetPanelAndBadges();
        }

        // ------------------------------------------------------------ 布局

        private void RefreshLayout(double now, Dictionary<long, string> lines)
        {
            try
            {
                if (!SimpleSingletonProvider<GameLogicManager>.hasInstance)
                {
                    ResetPanelAndBadges();
                    return;
                }

                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.battle == null)
                {
                    ResetPanelAndBadges();
                    return;
                }

                if (_panel == null || _panel.isDisposed || _panel.parent == null)
                {
                    _panel = FindPanel(now);
                }
                if (_panel == null)
                {
                    HideAll();
                    HideTip();
                    return;
                }

                UIBattleInfo_Com_Player battlePlayer = _panel.com_BattlePlayer;
                UIBattleInfo_Com_PlayerContainer container = battlePlayer != null ? battlePlayer.com_Container : null;
                if (container == null)
                {
                    HideAll();
                    HideTip();
                    return;
                }

                bool hudVisible = _panel.visible
                    && _panel.scaleX != 0f && _panel.scaleY != 0f
                    && battlePlayer.visible
                    && battlePlayer.scaleX != 0f && battlePlayer.scaleY != 0f
                    && container.visible
                    && container.scaleX != 0f && container.scaleY != 0f;
                if (!hudVisible)
                {
                    HideAll();
                    HideTip();
                    return;
                }

                UIBattleInfo_Button_PlayerInfo[] slotViews = new UIBattleInfo_Button_PlayerInfo[]
                {
                    container.com_Player_1,
                    container.com_Player_2,
                    container.com_Player_3,
                    container.com_Player_4
                };

                UpdateRestingHeadRect(slotViews);

                for (int i = 0; i < slotViews.Length; i++)
                {
                    try
                    {
                        RefreshSlot(i, slotViews[i], lines);
                    }
                    catch (Exception e)
                    {
                        HideSlot(i);
                        WarnOnce(e);
                    }
                }
            }
            catch (Exception e)
            {
                HideAll();
                HideTip();
                WarnOnce(e);
            }
        }

        /// <summary>找一个没在播动画、没旋转的槽，记下它头像在槽内的位置，四个槽共用。</summary>
        private void UpdateRestingHeadRect(UIBattleInfo_Button_PlayerInfo[] slotViews)
        {
            UIBattleInfo_Button_PlayerInfo visibleSlot = null;
            GObject visibleHead = null;
            UIBattleInfo_Button_PlayerInfo anySlot = null;
            GObject anyHead = null;

            for (int i = 0; i < slotViews.Length; i++)
            {
                UIBattleInfo_Button_PlayerInfo slot = slotViews[i];
                if (slot == null || slot.isDisposed) continue;
                UICom_PlayerInfo info = slot.com_player as UICom_PlayerInfo;
                if (info == null || info.isDisposed) continue;
                GObject head = info.com_Head;
                if (head == null || head.isDisposed || head.width <= 1f || head.height <= 1f) continue;

                if (info.actionShow != null && info.actionShow.playing) continue;
                if (Math.Abs(head.rotation) >= 0.01f || Math.Abs(info.rotation) >= 0.01f) continue;

                if (slot.visible && info.visible && head.visible)
                {
                    visibleSlot = slot;
                    visibleHead = head;
                    break;
                }

                if (anySlot == null)
                {
                    anySlot = slot;
                    anyHead = head;
                }
            }

            UIBattleInfo_Button_PlayerInfo chosenSlot = visibleSlot ?? anySlot;
            GObject chosenHead = visibleHead ?? anyHead;
            if (chosenSlot == null || chosenHead == null) return;

            Vector2 tl = chosenSlot.GlobalToLocal(chosenHead.LocalToGlobal(Vector2.zero));
            Vector2 br = chosenSlot.GlobalToLocal(chosenHead.LocalToGlobal(new Vector2(chosenHead.width, chosenHead.height)));
            float h = br.y - tl.y;
            if (h <= 0f) h = chosenHead.height;

            _restHeadX = tl.x;
            _restHeadY = tl.y;
            _restHeadH = h;
            _hasRestHeadRect = true;
        }

        private void RefreshSlot(int index, UIBattleInfo_Button_PlayerInfo slot, Dictionary<long, string> lines)
        {
            if (slot == null || slot.isDisposed || !slot.visible)
            {
                HideSlot(index);
                return;
            }

            BattlePlayerData pd = slot.PlayerData;
            if (pd == null || pd.player == null || pd.player.Id == 0)
            {
                HideSlot(index);
                return;
            }

            long playerId = pd.player.Id;
            string line;
            if (!lines.TryGetValue(playerId, out line) || string.IsNullOrEmpty(line))
            {
                HideSlot(index);
                return;
            }

            UICom_PlayerInfo info = slot.com_player as UICom_PlayerInfo;
            if (info == null || info.isDisposed || !info.visible || info.parent == null)
            {
                HideSlot(index);
                return;
            }

            GObject head = info.com_Head;
            if (head == null || head.isDisposed || !head.visible)
            {
                HideSlot(index);
                return;
            }

            SlotBadge badge = _slots[index];
            if (badge == null
                || badge.Box == null
                || badge.Box.isDisposed
                || !object.ReferenceEquals(badge.Slot, slot)
                || badge.Box.parent != slot
                || badge.PlayerId != playerId)
            {
                DisposeSlot(index);
                badge = CreateSlotBadge(index, slot, playerId);
                if (badge == null) return;
            }
            badge.Line = line;

            float restX, restY, restH;
            if (_hasRestHeadRect)
            {
                restX = _restHeadX;
                restY = _restHeadY;
                restH = _restHeadH;
            }
            else
            {
                float infoX = info.pivotAsAnchor ? info.x - info.pivotX * info.width : info.x;
                float infoY = info.pivotAsAnchor ? info.y - info.pivotY * info.height : info.y;
                float headX = head.pivotAsAnchor ? head.x - head.pivotX * head.width : head.x;
                float headY = head.pivotAsAnchor ? head.y - head.pivotY * head.height : head.y;
                restX = infoX + headX;
                restY = infoY + headY;
                restH = head.height;
            }

            float localX = restX - IconSize - Gap;
            float localY = restY + (restH - IconSize) * 0.5f;

            // 同一槽上有工具箱图标：以它的实际位置为准往左再挪一个身位
            // （它可能被玩家配置了尺寸/偏移，按它真实坐标算最稳）。
            GObject toys = FindToysBadge(slot);
            if (toys != null)
            {
                localX = toys.x - IconSize - Gap;
                localY = toys.y + (toys.height - IconSize) * 0.5f;
            }

            float minGlobalX = EdgeMargin;
            try
            {
                if (GRoot.inst != null) minGlobalX = GRoot.inst.LocalToGlobal(new Vector2(EdgeMargin, 0f)).x;
            }
            catch { minGlobalX = EdgeMargin; }

            Vector2 desiredGlobal = slot.LocalToGlobal(new Vector2(localX, localY));
            if (toys != null && desiredGlobal.x < minGlobalX)
            {
                // 左侧放不下时改放下方。工具箱图标可能比组队图标窄，居中后仍需检查左边界。
                localX = toys.x + (toys.width - IconSize) * 0.5f;
                localY = toys.y + toys.height + 2f;
                desiredGlobal = slot.LocalToGlobal(new Vector2(localX, localY));
            }
            if (desiredGlobal.x < minGlobalX)
            {
                desiredGlobal.x = minGlobalX;
                localX = slot.GlobalToLocal(desiredGlobal).x;
            }

            if (Math.Abs(localX - badge.Box.x) > 0.01f || Math.Abs(localY - badge.Box.y) > 0.01f)
            {
                badge.Box.SetXY(localX, localY);
            }

            if (badge.Box.parent != null)
            {
                int topIndex = badge.Box.parent.numChildren - 1;
                if (topIndex >= 0 && badge.Box.parent.GetChildIndex(badge.Box) != topIndex)
                {
                    badge.Box.parent.SetChildIndex(badge.Box, topIndex);
                }
            }
            badge.Box.visible = true;
        }

        /// <summary>同一个槽上「工具箱玩家标识」挂的图标；没有或不可见时返回 null。</summary>
        private static GObject FindToysBadge(GComponent slot)
        {
            try
            {
                int count = slot.numChildren;
                for (int i = 0; i < count; i++)
                {
                    GObject child = slot.GetChildAt(i);
                    if (child == null || child.isDisposed) continue;
                    if (!string.Equals(child.name, ToysBadgeName, StringComparison.Ordinal)) continue;
                    if (!child.visible || child.width <= 0f) continue;
                    return child;
                }
            }
            catch { }
            return null;
        }

        private SlotBadge CreateSlotBadge(int index, UIBattleInfo_Button_PlayerInfo slot, long playerId)
        {
            GComponent box = new GComponent();
            box.name = "TeammateCheckMod.Badge";
            box.touchable = false;
            box.opaque = false;
            box.sortingOrder = 120;
            box.SetSize(IconSize, IconSize);

            // 外圈白边 → 黑底 → 圆形裁剪的头像，和工具箱图标的圆形头像一模一样。
            float s = IconSize;
            float outerMargin = s * (1.5f / 96f);
            float outerDiam = Mathf.Max(2f, s - outerMargin * 2f);
            float ring = Mathf.Max(0.8f, s * (1.5f / 96f));
            float innerDiam = Mathf.Max(1f, outerDiam - ring * 2f);
            float innerOffset = (s - innerDiam) * 0.5f;

            GGraph rim = new GGraph { touchable = false };
            rim.SetXY(outerMargin, outerMargin);
            rim.SetSize(outerDiam, outerDiam);
            rim.DrawEllipse(outerDiam, outerDiam, RimColor);
            box.AddChild(rim);

            GGraph bg = new GGraph { touchable = false };
            bg.SetXY(innerOffset, innerOffset);
            bg.SetSize(innerDiam, innerDiam);
            bg.DrawEllipse(innerDiam, innerDiam, IconBgColor);
            box.AddChild(bg);

            GComponent clip = new GComponent();
            clip.name = "TeammateCheckMod.IconClip";
            clip.touchable = false;
            clip.opaque = false;
            clip.SetXY(innerOffset, innerOffset);
            clip.SetSize(innerDiam, innerDiam);

            UI.TextureLoader icon = new UI.TextureLoader();
            icon.name = "TeammateCheckMod.Icon";
            icon.touchable = false;
            icon.autoSize = false;
            icon.fill = FillType.Scale;
            icon.align = AlignType.Center;
            icon.verticalAlign = VertAlignType.Middle;
            icon.showErrorSign = false;
            icon.SetXY(0f, 0f);
            icon.SetSize(innerDiam, innerDiam);

            GGraph mask = new GGraph { touchable = false };
            mask.SetXY(0f, 0f);
            mask.SetSize(innerDiam, innerDiam);
            mask.DrawEllipse(innerDiam, innerDiam, Color.white);

            clip.AddChild(icon);
            clip.AddChild(mask);
            clip.mask = mask.displayObject;
            box.AddChild(clip);
            icon.url = IconAssetKey;

            slot.AddChild(box);

            SlotBadge badge = new SlotBadge();
            badge.Slot = slot;
            badge.Box = box;
            badge.Icon = icon;
            badge.Clip = clip;
            badge.PlayerId = playerId;
            _slots[index] = badge;
            return badge;
        }

        // ------------------------------------------------------------ 悬停提示

        private void UpdateHover()
        {
            try
            {
                Vector2 pointer;
                if (!TryReadStagePointer(out pointer))
                {
                    HideTip();
                    return;
                }

                SlotBadge hit = null;
                for (int i = 0; i < _slots.Length; i++)
                {
                    SlotBadge b = _slots[i];
                    if (b == null || b.Box == null || b.Box.isDisposed || !b.Box.visible) continue;
                    if (b.Box.width <= 0f || b.Box.height <= 0f) continue;

                    Vector2 local = b.Box.GlobalToLocal(pointer);
                    if (local.x >= -2f && local.x <= b.Box.width + 2f
                        && local.y >= -2f && local.y <= b.Box.height + 2f)
                    {
                        hit = b;
                        break;
                    }
                }

                if (hit != null) ShowTip(hit.Box, hit.Line);
                else HideTip();
            }
            catch
            {
                HideTip();
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int ReadScreenHeightRaw() => Screen.height;

        private static bool TryReadStagePointer(out Vector2 pointer)
        {
            pointer = Vector2.zero;
            try
            {
                if (!_mouseProbed)
                {
                    _mouseProbed = true;
                    Type inputType = RuntimeAssemblyService.FindType("UnityEngine.Input")
                        ?? RuntimeAssemblyService.FindTypeBySimpleName("Input");
                    if (inputType != null)
                    {
                        _mousePosProp = inputType.GetProperty("mousePosition", BindingFlags.Public | BindingFlags.Static);
                        if (_mousePosProp != null)
                        {
                            try
                            {
                                MethodInfo getter = _mousePosProp.GetGetMethod();
                                if (getter != null)
                                {
                                    _mouseGetter = (Func<Vector3>)Delegate.CreateDelegate(typeof(Func<Vector3>), getter);
                                }
                            }
                            catch { _mouseGetter = null; }
                        }
                    }
                }

                if (_mouseGetter != null)
                {
                    Vector3 v = _mouseGetter();
                    pointer = new Vector2(v.x, ReadScreenHeightRaw() - v.y);
                    return true;
                }

                if (_mousePosProp != null)
                {
                    object raw = _mousePosProp.GetValue(null, null);
                    if (raw is Vector3)
                    {
                        Vector3 v = (Vector3)raw;
                        pointer = new Vector2(v.x, ReadScreenHeightRaw() - v.y);
                        return true;
                    }
                }
            }
            catch { }

            try
            {
                if (Stage.inst != null)
                {
                    pointer = Stage.inst.touchPosition;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private void ShowTip(GComponent owner, string line)
        {
            if (owner == null || owner.isDisposed || string.IsNullOrEmpty(line)) return;
            GRoot root = GRoot.inst;
            if (root == null) return;

            EnsureTip(root);
            if (_tipBox == null || _tipBox.isDisposed) return;

            if (!string.Equals(_tipLine, line, StringComparison.Ordinal))
            {
                _tipLine = line;
                _tipTitle.text = "疑似组队";
                _tipBody.text = line;

                float w = Mathf.Max(_tipTitle.textWidth, _tipBody.textWidth) + TipPadX * 2f;
                float h = _tipTitle.textHeight + TipLineGap + _tipBody.textHeight + TipPadY * 2f;
                if (w < 120f) w = 120f;

                _tipTitle.SetXY(TipPadX, TipPadY);
                _tipBody.SetXY(TipPadX, TipPadY + _tipTitle.textHeight + TipLineGap);

                float[] outer = new float[] { 10f, 10f, 10f, 10f };
                float[] inner = new float[] { 9f, 9f, 9f, 9f };
                _tipBox.SetSize(w, h);
                _tipBorder.DrawRoundRect(w, h, TipBorderColor, outer);
                _tipBg.SetXY(1f, 1f);
                _tipBg.DrawRoundRect(w - 2f, h - 2f, TipFillColor, inner);
            }

            float tw = _tipBox.width;
            float th = _tipBox.height;
            Vector2 ownerTL = root.GlobalToLocal(owner.LocalToGlobal(Vector2.zero));
            Vector2 ownerBR = root.GlobalToLocal(owner.LocalToGlobal(new Vector2(owner.width, owner.height)));

            float x = ownerBR.x + TipGap;
            float y = (ownerTL.y + ownerBR.y - th) * 0.5f;

            float maxX = Mathf.Max(4f, root.width - tw - 4f);
            float maxY = Mathf.Max(4f, root.height - th - 4f);
            if (x > maxX) x = ownerTL.x - tw - TipGap;
            x = Mathf.Clamp(x, 4f, maxX);
            y = Mathf.Clamp(y, 4f, maxY);

            _tipBox.SetXY(x, y);
            _tipBox.sortingOrder = TipSortingOrder;
            _tipBox.visible = true;
        }

        private void EnsureTip(GRoot root)
        {
            if (_tipBox != null && !_tipBox.isDisposed && _tipBox.parent == root) return;

            DisposeTip();

            _tipBox = new GComponent();
            _tipBox.name = "TeammateCheckMod.Tooltip";
            _tipBox.touchable = false;
            _tipBox.opaque = false;
            _tipBox.sortingOrder = TipSortingOrder;

            _tipBorder = new GGraph { touchable = false };
            _tipBg = new GGraph { touchable = false };
            _tipTitle = new GTextField { touchable = false, singleLine = true, autoSize = AutoSizeType.Both };
            _tipBody = new GTextField { touchable = false, singleLine = true, autoSize = AutoSizeType.Both };
            _tipTitle.textFormat = Format(TipTitleSize, TipTitleColor, true);
            _tipBody.textFormat = Format(TipBodySize, TipBodyColor, false);

            _tipBox.AddChild(_tipBorder);
            _tipBox.AddChild(_tipBg);
            _tipBox.AddChild(_tipTitle);
            _tipBox.AddChild(_tipBody);

            root.AddChild(_tipBox);
            _tipBox.visible = false;
            _tipLine = null;
        }

        private static TextFormat Format(int size, Color color, bool bold)
        {
            TextFormat format = new TextFormat();
            format.size = size;
            format.color = color;
            format.bold = bold;
            format.font = UIConfig.defaultFont;
            return format;
        }

        private void HideTip()
        {
            try
            {
                if (_tipBox != null && !_tipBox.isDisposed) _tipBox.visible = false;
            }
            catch { }
        }

        private void DisposeTip()
        {
            try
            {
                if (_tipBox != null)
                {
                    if (_tipBox.parent != null) _tipBox.parent.RemoveChild(_tipBox, true);
                    else if (!_tipBox.isDisposed) _tipBox.Dispose();
                }
            }
            catch { }
            _tipBox = null;
            _tipBorder = null;
            _tipBg = null;
            _tipTitle = null;
            _tipBody = null;
            _tipLine = null;
        }

        // ------------------------------------------------------------ 查找 / 清理

        private UIBattleInfoPanel FindPanel(double now)
        {
            if (now < _nextPanelSearchAt) return null;
            _nextPanelSearchAt = now + PanelSearchIntervalSeconds;
            if (GRoot.inst == null) return null;
            return WalkForPanel(GRoot.inst, 0);
        }

        private static UIBattleInfoPanel WalkForPanel(GObject node, int depth)
        {
            if (node == null || depth > MaxWalkDepth) return null;
            UIBattleInfoPanel panel = node as UIBattleInfoPanel;
            if (panel != null) return panel;

            GComponent comp = node as GComponent;
            if (comp != null)
            {
                int count = comp.numChildren;
                for (int i = 0; i < count; i++)
                {
                    UIBattleInfoPanel found = WalkForPanel(comp.GetChildAt(i), depth + 1);
                    if (found != null) return found;
                }
            }
            return null;
        }

        private void HideAll()
        {
            for (int i = 0; i < _slots.Length; i++) HideSlot(i);
        }

        private void HideSlot(int index)
        {
            SlotBadge badge = _slots[index];
            if (badge != null && badge.Box != null && !badge.Box.isDisposed) badge.Box.visible = false;
        }

        private void DisposeSlot(int index)
        {
            SlotBadge badge = _slots[index];
            _slots[index] = null;
            if (badge == null || badge.Box == null) return;
            try
            {
                if (badge.Clip != null && !badge.Clip.isDisposed) badge.Clip.mask = null;
                if (badge.Box.parent != null) badge.Box.parent.RemoveChild(badge.Box, true);
                else if (!badge.Box.isDisposed) badge.Box.Dispose();
            }
            catch { }
        }

        private void ResetPanelAndBadges()
        {
            for (int i = 0; i < _slots.Length; i++) DisposeSlot(i);
            _panel = null;
            _hasRestHeadRect = false;
            _restHeadX = 0f;
            _restHeadY = 0f;
            _restHeadH = 0f;
        }

        private void WarnOnce(Exception e)
        {
            if (_warned) return;
            _warned = true;
            try
            {
                if (_warn != null) _warn("局内组队图标渲染异常: " + (e != null ? e.Message : "unknown"));
            }
            catch { }
        }
    }
}
