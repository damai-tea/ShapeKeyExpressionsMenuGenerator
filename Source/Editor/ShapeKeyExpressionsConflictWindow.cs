// ============================================================================
//  ShapeKeyExpressionsConflictWindow.cs
//  菜单 / 参数生成器的「已有同类资产」高危确认弹窗：
//    · 自绘全屏模态窗（沿用形态键开关动画生成器的警告弹窗脚本）
//    · 思源宋体两套字重（标题 Heavy / 正文 Regular）/ 16:9 全屏自适应
//    · 红黑警戒条仅在窗口内滚动 / 三步解锁（勾选 → 手打关键字 → 长按确认）
//    · 新增「解决方式」下拉菜单：删除 / 融合 / 重命名（菜单与参数共用同一个选择）
// ============================================================================

using UnityEngine;
using UnityEditor;
using System;
using System.IO;
using System.Collections.Generic;

namespace VrcExpressionMenuGenerator
{
    // 冲突弹窗的结果（与下拉菜单三项 + 取消对应）
    public enum ExprConflictChoice
    {
        Abort,    // 取消，什么都不做（关窗 / Esc 也算取消）
        Delete,   // 删除：直接删掉输出文件夹里已有的菜单 / 参数资产（不备份）
        Merge,    // 融合：保留已有资产并合并新内容
        Rename    // 重命名：不改旧资产，给本次生成的新资产加编号并挂到 Descriptor
    }

    public class ExprConflictContext
    {
        public string Headline = "输出文件夹里已经存在同类资产";
        public string BodyRich = "";

        public string DangerTitle = "";
        public string DangerNote = "";
        public readonly List<string> DangerItems = new List<string>();

        public string WarnTitle = "";
        public string WarnNote = "";
        public readonly List<string> WarnItems = new List<string>();

        public float HoldSeconds = 2.6f;
        public ExprConflictChoice DefaultChoice = ExprConflictChoice.Merge;
        public string BannerText = "非常事態";
    }
public class ExprConflictConfirmWindow : EditorWindow
{
    private ExprConflictContext ctx;
    private static ExprConflictChoice s_result = ExprConflictChoice.Abort;

    private ExprConflictChoice selected = ExprConflictChoice.Merge;
    private bool ack;
    private string typed = "";
    private bool showFull;
    private Vector2 scroll;
    private Vector2 listScroll;
    private float hold;
    private double holdStart;
    private bool holding;
    private bool closeRequested;
    private double lastRepaint;
    private ExprConflictChoice? pending;

    private static GUIStyle _rich, _richHeavy, _headline, _centerBig, _btn, _cancelBtn;
    private static GUIStyle _panelRed, _panelAmber, _panelDark;
    private static GUIStyle _bannerCore, _bannerGlow;
    private static Font _bannerFont;
    private static Font _displayFont;
    private static Font _bodyFont;
    private static bool _bannerFontIsHeavy;
    private static Texture2D _vignette, _hazard;

    public static ExprConflictChoice Prompt(ExprConflictContext c)
    {
        s_result = ExprConflictChoice.Abort;

        // 提前解析并缓存字体（只读，不改字体导入设置），放在开窗之前做
        PrepareFonts();

        var w = CreateInstance<ExprConflictConfirmWindow>();
        w.ctx = c ?? new ExprConflictContext();
        w.selected = w.ctx.DefaultChoice == ExprConflictChoice.Abort
            ? ExprConflictChoice.Merge
            : w.ctx.DefaultChoice;
        w.titleContent = new GUIContent("▲ 已有资产冲突确认");

        // 以当前焦点窗口所在的显示器为锚点居中并放大（多显示器 / 非 100% 缩放下不再固定写死 (0,0)）；
        // 允许自由拖动改大小，布局会跟着换档。
        float pp = EditorGUIUtility.pixelsPerPoint;
        if (pp <= 0f) pp = 1f;

        // Screen / DisplayInfo 给的是物理像素，EditorWindow.position 用的是 DPI 缩放后的点
        float sw = 0f, sh = 0f;
        try
        {
            DisplayInfo di = Screen.mainWindowDisplayInfo;
            if (di.width > 0 && di.height > 0)
            {
                sw = di.width / pp;
                sh = di.height / pp;
            }
        }
        catch { }
        if (sw <= 0f || sh <= 0f)
        {
            var res = Screen.currentResolution;
            sw = res.width / pp;
            sh = res.height / pp;
        }

        EditorWindow anchorWindow = EditorWindow.focusedWindow;
        Rect anchor = anchorWindow != null ? anchorWindow.position : new Rect(0f, 0f, sw, sh);
        float targetW = Mathf.Clamp(Mathf.Max(anchor.width + 160f, 1000f), 900f, Mathf.Max(900f, sw));
        float targetH = Mathf.Clamp(Mathf.Max(anchor.height + 120f, 680f), 620f, Mathf.Max(620f, sh));
        float px = anchor.x + (anchor.width - targetW) * 0.5f;
        float py = anchor.y + (anchor.height - targetH) * 0.5f;

        w.minSize = new Vector2(760f, 540f);
        w.maxSize = new Vector2(20000f, 20000f);
        w.position = new Rect(px, py, targetW, targetH);
        w.ShowModalUtility();
        return s_result;
    }

    private void OnEnable()
    {
        EditorApplication.update += Tick;
    }

    private void OnDisable()
    {
        EditorApplication.update -= Tick;
    }

    // 让警戒条 / 呼吸光晕在鼠标不动时也继续流动（不依赖鼠标事件触发重绘）
    // 同时负责真正关闭窗口：关闭发生在 update 回调里，不在 OnGUI 中间，
    // 这样绝不会把 GUILayout 的组栈弄丢（那才是「弹窗关了但主窗口点不动」的元凶）。
    private void Tick()
    {
        if (closeRequested)
        {
            CloseSafely();
            return;
        }

        double now = EditorApplication.timeSinceStartup;
        if (now - lastRepaint < 1.0 / 30.0) return;
        lastRepaint = now;
        Repaint();
    }

    // 只记录结果，不在这里关窗
    private void Finish(ExprConflictChoice r)
    {
        if (closeRequested) return;
        closeRequested = true;
        s_result = r;
        Repaint();
    }

    private void CloseSafely()
    {
        EditorApplication.update -= Tick;
        if (this != null) Close();
    }

    private void OnGUI()
    {
        try
        {
            OnGUICore();
        }
        catch (ExitGUIException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            Finish(ExprConflictChoice.Abort);
        }
    }

    private void OnGUICore()
    {
        // 已经决定关闭：这一帧什么都不画，直接关。
        // 这里是 OnGUI 的最外层（没有任何 GUILayout 组压栈），关闭最安全。
        if (closeRequested)
        {
            CloseSafely();
            return;
        }

        if (ctx == null) { Finish(ExprConflictChoice.Abort); return; }

        double now = EditorApplication.timeSinceStartup;

        EnsureStyles();

        var e = Event.current;
        if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
        {
            Finish(ExprConflictChoice.Abort);
            return;
        }

        Rect full = new Rect(0f, 0f, position.width, position.height);
        EditorGUI.DrawRect(full, new Color(0.035f, 0.017f, 0.018f, 1f));
        if (_vignette != null)
            GUI.DrawTexture(full, _vignette, ScaleMode.StretchToFill);

        DrawHazard(new Rect(0f, 0f, full.width, 22f), now, 0.55f);
        DrawHazard(new Rect(0f, full.height - 22f, full.width, 22f), now, -0.8f);

        // 全屏覆盖时也留一圈边距，别让字贴到屏幕边缘
        float padX = Mathf.Clamp(full.width * 0.025f, 18f, 140f);
        float padY = Mathf.Clamp(full.height * 0.03f, 24f, 90f);
        var area = new Rect(padX, padY + 22f, full.width - padX * 2f, full.height - padY * 2f - 44f);
        float W = area.width;
        float H = area.height;
        // 三档布局：窄屏单列 / 常规双列 / 超宽三列
        bool compact = W < 1020f;
        bool ultra = W >= 1680f;
        bool unlocked = false;
        GUILayout.BeginArea(area);
        try
        {
        scroll = GUILayout.BeginScrollView(scroll, GUIStyle.none, GUIStyle.none);
        try
        {

        // 标题字号跟着窗口宽度走，最大化时不至于糊成一小撮
        _headline.fontSize = Mathf.RoundToInt(Mathf.Clamp(W / 46f, 24f, 48f));

        string blinkHex = ColorUtility.ToHtmlStringRGB(
            new Color(1f, 0.28f, 0.28f, 0.45f + 0.55f * Mathf.PingPong((float)now * 1.9f, 1f)));
        GUILayout.Label($"<size=14><b><color=#{blinkHex}>■ 请先读完本页，再决定要不要点下面那个键</color></b></size>", _rich);
        GUILayout.Space(8f);

        const float gap = 26f;

        // 清单栏：高度按窗口可用高度给，窗口拉大清单跟着变长
        void DrawListColumn(float hgt)
        {
            GUILayout.Label("<size=14><color=#B08A8A>本 页 清 单</color></size>", _richHeavy);
            GUILayout.Space(6f);

            listScroll = GUILayout.BeginScrollView(listScroll, GUILayout.Height(hgt));

            if (ctx.DangerItems.Count > 0)
            {
                GUILayout.BeginVertical(_panelRed);
                GUILayout.Label(
                    $"<size=18><b><color=#FF6B60>{ctx.DangerTitle}（{ctx.DangerItems.Count}）</color></b></size>", _richHeavy);
                if (!string.IsNullOrEmpty(ctx.DangerNote))
                    GUILayout.Label($"<size=14><color=#C9A3A3>{ctx.DangerNote}</color></size>", _rich);
                GUILayout.Space(6f);
                DrawList(ctx.DangerItems, new Color(0.95f, 0.62f, 0.6f, 1f));
                GUILayout.EndVertical();
            }

            if (ctx.WarnItems.Count > 0)
            {
                GUILayout.BeginVertical(_panelAmber);
                GUILayout.Label(
                    $"<size=20><b><color=#FFC46B>{ctx.WarnTitle}（{ctx.WarnItems.Count}）</color></b></size>", _richHeavy);
                if (!string.IsNullOrEmpty(ctx.WarnNote))
                    GUILayout.Label($"<size=15><color=#E4CDA6>{ctx.WarnNote}</color></size>", _rich);
                GUILayout.Space(6f);
                DrawList(ctx.WarnItems, new Color(1f, 0.82f, 0.55f, 1f));
                GUILayout.EndVertical();
            }

            if (ctx.DangerItems.Count == 0 && ctx.WarnItems.Count == 0)
            {
                GUILayout.BeginVertical(_panelDark);
                GUILayout.Label("<size=15><color=#C9C9C9>本次没有列出文件清单，风险点见右侧说明。</color></size>", _rich);
                GUILayout.EndVertical();
            }

            GUILayout.EndScrollView();
        }

        void DrawHeadline()
        {
            GUILayout.Space(16f);
            GUILayout.Label($"<color=#FF3B30>{ctx.Headline}</color>", _headline);
            GUILayout.Space(12f);
        }

        // ── 解决方式展示：下拉菜单已放在主窗口「步骤 3：输出文件夹」上方 ──
        void DrawChoiceSelector()
        {
            GUILayout.Space(16f);
            GUILayout.BeginVertical(_panelDark);
            GUILayout.Label("<size=18><b><color=#FFD27A>已选解决方式：" + ChoiceWord(selected) + "</color></b></size>", _richHeavy);
            GUILayout.Space(6f);
            GUILayout.Label(DescribeChoice(selected), _rich);
            GUILayout.Space(4f);
            GUILayout.Label(
                "<size=13><color=#9A8A8A>下拉菜单位于主窗口「步骤 3：输出文件夹」上方；要改方案请取消 / 关窗后回去修改。</color></size>",
                _rich);
            GUILayout.EndVertical();
        }

        if (compact)
        {
            // ── 窄屏：全部竖着排 ──
            DrawEmergencyBanner(now);
            DrawHeadline();
            if (!string.IsNullOrEmpty(ctx.BodyRich))
                GUILayout.Label(ctx.BodyRich, _rich);
            GUILayout.Space(16f);
            DrawListColumn(Mathf.Clamp(H * 0.32f, 220f, 520f));
        }
        else if (ultra)
        {
            // ── 超宽（大屏 / 全屏）：海报+标题 | 正文 | 清单 三列 ──
            float leftW = Mathf.Clamp(W * 0.38f, 460f, 860f);
            float midW = Mathf.Clamp(W * 0.30f, 380f, 700f);
            float rightW = Mathf.Max(320f, W - leftW - midW - gap * 2f);

            GUILayout.BeginHorizontal();

            GUILayout.BeginVertical(GUILayout.Width(leftW));
            DrawEmergencyBanner(now);
            DrawHeadline();
            GUILayout.EndVertical();

            GUILayout.Space(gap);

            GUILayout.BeginVertical(GUILayout.Width(midW));
            if (!string.IsNullOrEmpty(ctx.BodyRich))
                GUILayout.Label(ctx.BodyRich, _rich);
            GUILayout.EndVertical();

            GUILayout.Space(gap);

            GUILayout.BeginVertical(GUILayout.Width(rightW));
            DrawListColumn(Mathf.Clamp(H * 0.68f, 320f, 1200f));
            GUILayout.EndVertical();

            GUILayout.EndHorizontal();
        }
        else
        {
            // ── 常规：左海报+正文，右清单 ──
            float leftW = Mathf.Clamp(W * 0.54f, 460f, 780f);
            float rightW = Mathf.Max(380f, W - leftW - gap);

            GUILayout.BeginHorizontal();

            GUILayout.BeginVertical(GUILayout.Width(leftW));
            DrawEmergencyBanner(now);
            DrawHeadline();
            if (!string.IsNullOrEmpty(ctx.BodyRich))
                GUILayout.Label(ctx.BodyRich, _rich);
            GUILayout.EndVertical();

            GUILayout.Space(gap);

            GUILayout.BeginVertical(GUILayout.Width(rightW));
            DrawListColumn(Mathf.Clamp(H * 0.62f, 300f, 1000f));
            GUILayout.EndVertical();

            GUILayout.EndHorizontal();
        }

        DrawChoiceSelector();

        GUILayout.Space(20f);
        DrawRule(new Color(0.55f, 0.1f, 0.1f, 0.8f), 1f);
        GUILayout.Space(16f);

        string requiredWord = ChoiceWord(selected);
        bool wordOk = string.Equals((typed ?? "").Trim(), requiredWord, StringComparison.Ordinal);
        unlocked = ack && wordOk;

        GUILayout.Label("<size=17><color=#FF8C82>要真正点下去，必须依次完成这三步</color></size>", _richHeavy);
        GUILayout.Space(10f);

        void StepOne()
        {
            GUILayout.Label("<size=16><color=#FFFFFF>① 我已阅读并理解后果</color></size>", _richHeavy);
            GUILayout.Space(8f);
            var cbRect = GUILayoutUtility.GetRect(new GUIContent("x"), _rich, GUILayout.Height(28f));
            ack = EditorGUI.ToggleLeft(cbRect, "  我确认：看清了上面的后果，愿意继续", ack);
        }

        void StepTwo()
        {
            GUILayout.Label(
                $"<size=16><color=#FFFFFF>② 手打关键字 <color=#FF5A4E>「{requiredWord}」</color></color></size>", _richHeavy);
            GUILayout.Space(8f);
            typed = EditorGUILayout.TextField(typed ?? "", GUILayout.Height(28f));
            GUILayout.Label(
                wordOk
                    ? "<size=14><color=#7EDC8A>● 关键字正确</color></size>"
                    : "<size=14><color=#9A7A7A>关键字必须与主窗口所选方案一致（删除 / 融合 / 重命名），复制粘贴也算</color></size>", _rich);
        }

        void StepThree()
        {
            GUILayout.Label(
                $"<size=16><color=#FFFFFF>③ 按住 {ctx.HoldSeconds:0.0} 秒不松手</color></size>", _richHeavy);
            GUILayout.Space(8f);
            DrawHoldButton(unlocked);
        }

        if (compact || W < 1200f)
        {
            StepOne();
            GUILayout.Space(14f);
            StepTwo();
            GUILayout.Space(14f);
            StepThree();
        }
        else
        {
            GUILayout.BeginHorizontal();

            GUILayout.BeginVertical(GUILayout.Width(460f));
            StepOne();
            GUILayout.EndVertical();

            GUILayout.Space(24f);

            GUILayout.BeginVertical(GUILayout.Width(360f));
            StepTwo();
            GUILayout.EndVertical();

            GUILayout.Space(24f);

            GUILayout.BeginVertical();
            StepThree();
            GUILayout.EndVertical();

            GUILayout.EndHorizontal();
        }

        GUILayout.Space(10f);
        GUILayout.Label(
            $"<size=14><color=#8A6A6A>完成度 {(ack ? 1 : 0) + (wordOk ? 1 : 0)}/2（长按按钮算第三步）· 关闭窗口 = 取消，不会执行任何操作</color></size>", _rich);

        GUILayout.Space(12f);
        }
        finally
        {
            GUILayout.EndScrollView();
        }

        void DrawLockNote(float h, float w)
        {
            var lockRect = GUILayoutUtility.GetRect(new GUIContent("x"), _btn,
                GUILayout.Height(h), GUILayout.Width(w));
            EditorGUI.DrawRect(lockRect, new Color(0.12f, 0.05f, 0.05f, 1f));
            GUI.Label(lockRect,
                unlocked ? "→ 确认键在上面第 ③ 步" : "确认键已锁定",
                _centerBig);
        }

        if (compact)
        {
            // 窄屏：按钮竖着排，别挤成一条缝
            if (GUILayout.Button("取消（最安全）", _cancelBtn, GUILayout.Height(56f)))
                pending = ExprConflictChoice.Abort;

            GUILayout.Space(6f);
            DrawLockNote(50f, area.width);
        }
        else
        {
            GUILayout.BeginHorizontal();

            if (GUILayout.Button("取消（最安全）", _cancelBtn, GUILayout.Height(52f), GUILayout.Width(260f)))
                pending = ExprConflictChoice.Abort;

            GUILayout.Space(6f);
            DrawLockNote(52f, 240f);

            GUILayout.EndHorizontal();
        }
        }
        finally
        {
            GUILayout.EndArea();
        }

        // 所有控件都画完、EndArea 之后才真正提交结果，避免绘制中途销毁窗口
        if (pending.HasValue)
        {
            var result = pending.Value;
            pending = null;
            Finish(result);
            return;
        }

        // 自驱动重绘：不再做「帧间隔够不够」的节流。
        // 之前那次节流正好踩到坑：一帧刚画完，时间差不足 33ms 就跳过排下一帧，
        // 于是一帧之后彻底不再重绘 —— 表现就是警戒条只在鼠标动时才动。
        // 动画位移本身是按 timeSinceStartup 算的，帧率高低不影响速度，直接每帧排。
        Repaint();
    }

    // 第三个驱动：某些模态状态下 EditorApplication.update 不一定被泵到，
    // OnInspectorUpdate 是按固定频率回调的，用来兜底。
    private void OnInspectorUpdate()
    {
        if (!closeRequested) Repaint();
    }

    // ── 「非常事態」横幅 ────────────────────────────────────────────────────
    //  参考你给的海报：纯黑底 + 上下红黑警戒斜纹 + 粗体血红大字 + 外发光。
    //  动态：第 1 秒整块亮着，第 2 秒整块全黑（硬切，不做淡入淡出，压迫感更强）。
    private void DrawEmergencyBanner(double now)
    {
        const float h = 178f;
        var rect = GUILayoutUtility.GetRect(0f, h, GUILayout.ExpandWidth(true), GUILayout.Height(h));

        EditorGUI.DrawRect(rect, Color.black);

        bool lit = (now % 2.0) < 1.0;

        DrawHazard(new Rect(rect.x, rect.y, rect.width, 24f), now, 1.1f);
        DrawHazard(new Rect(rect.x, rect.yMax - 24f, rect.width, 24f), now, -0.9f);

        if (!lit) return;

        EnsureBannerFont();
        if (_bannerCore == null) return;

        string text = string.IsNullOrEmpty(ctx.BannerText) ? "非常事態" : ctx.BannerText;
        if (string.IsNullOrEmpty(text)) return;

        // 按可用宽度反算字号，让这几个字正好撑满横幅（不再写死 120）
        int n = text.Length;
        float usable = rect.width - 40f;
        float tracking = 0f;
        int fs = Mathf.Clamp(
            Mathf.FloorToInt(usable / (n + 0.24f * Mathf.Max(0, n - 1))), 40, 160);
        tracking = fs * 0.24f;

        _bannerCore.fontSize = fs;
        _bannerGlow.fontSize = fs;

        var widths = new float[n];
        float total = 0f;
        for (int i = 0; i < n; i++)
        {
            widths[i] = _bannerCore.CalcSize(new GUIContent(text[i].ToString())).x;
            total += widths[i];
        }
        total += tracking * Mathf.Max(0, n - 1);

        float x = rect.x + (rect.width - total) * 0.5f;
        float cy = rect.y + rect.height * 0.5f;

        for (int i = 0; i < n; i++)
        {
            string ch = text[i].ToString();
            float w = widths[i];
            var cr = new Rect(x, cy - fs * 0.72f, w, fs * 1.44f);

            // 外发光：8 个方向 × 2 圈，用低透明度重复绘制堆出辉光
            for (int dir = 0; dir < 8; dir++)
            {
                float ang = dir * Mathf.PI / 4f;
                float cos = Mathf.Cos(ang), sin = Mathf.Sin(ang);
                for (int ring = 0; ring < 2; ring++)
                {
                    float rad = fs * 0.05f + ring * fs * 0.09f;
                    var gr = new Rect(cr.x + cos * rad, cr.y + sin * rad, cr.width, cr.height);
                    GUI.Label(gr, ch, _bannerGlow);
                }
            }

            GUI.Label(cr, ch, _bannerCore);
            x += w + tracking;
        }
    }

    private void EnsureBannerFont()
    {
        // 字体如果在窗口开着的时候才解析出来，这里会自动重建样式，不会继续用旧的
        var font = ResolveBannerFont();

        // 横幅这几个字必须本字体全覆盖，否则又会出现「一半粗一半细」的鬼样子
        string bannerText = string.IsNullOrEmpty(ctx.BannerText) ? "非常事態" : ctx.BannerText;
        if (!CoversAll(font, bannerText)) font = ResolveBodyFont();

        if (_bannerCore != null && ReferenceEquals(_bannerCore.font, font)) return;

        bool heavy = _bannerFontIsHeavy && ReferenceEquals(font, _bannerFont);

        _bannerCore = new GUIStyle(GUI.skin.label)
        {
            font = font,
            fontSize = 120,
            // 思源 Heavy 本身就是特粗，再叠 Bold 会糊成一团
            fontStyle = heavy ? FontStyle.Normal : FontStyle.Bold,
            alignment = TextAnchor.MiddleCenter,
            clipping = TextClipping.Overflow,
            richText = false,
            padding = new RectOffset(0, 0, 0, 0),
            margin = new RectOffset(0, 0, 0, 0)
        };
        _bannerCore.normal.textColor = new Color(1f, 0.09f, 0.21f, 1f);
        _bannerCore.hover.textColor = _bannerCore.normal.textColor;
        _bannerCore.active.textColor = _bannerCore.normal.textColor;

        _bannerGlow = new GUIStyle(GUI.skin.label)
        {
            font = font,
            fontSize = 120,
            fontStyle = _bannerCore.fontStyle,
            alignment = TextAnchor.MiddleCenter,
            clipping = TextClipping.Overflow,
            richText = false,
            padding = new RectOffset(0, 0, 0, 0),
            margin = new RectOffset(0, 0, 0, 0)
        };
        _bannerGlow.normal.textColor = new Color(1f, 0.02f, 0.09f, 0.13f);
        _bannerGlow.hover.textColor = _bannerGlow.normal.textColor;
        _bannerGlow.active.textColor = _bannerGlow.normal.textColor;
    }

    // 在弹窗出现之前把字体准备好（只读解析并打日志，不改工程字体导入设置）
    public static void PrepareFonts()
    {
        try
        {
            // 上次解析出来的是坏结果（比如字体刚导入还没加载完）就不要一直用下去
            if (_displayFont != null && !LooksUsable(_displayFont)) _displayFont = null;
            if (_bodyFont != null && !LooksUsable(_bodyFont)) _bodyFont = null;

            var display = ResolveDisplayFont();
            var body = ResolveBodyFont();

            const string bannerText = "非常事態";
            bool bannerOk = CoversAll(display, bannerText);

            const string probe = "动确认层时删这关键险";
            int miss = 0;
            foreach (char c in probe) if (!SafeHasChar(body, c)) miss++;

            Debug.Log($"[菜单与参数同步] 字体：标题={(display != null ? display.name : "null")}（覆盖「{bannerText}」={bannerOk}）/ 正文={(body != null ? body.name : "null")} / 常用简中缺失 {miss}/{probe.Length}");
            if (display == null || body == null)
                Debug.LogWarning("[菜单与参数同步] 未使用内置思源宋体字集（已回退系统字体）。若工程字体不是 Dynamic 导入，请手动在 Inspector 将 Character 设为 Dynamic；本工具不会自动修改导入设置。");
        }
        catch (Exception ex) { Debug.LogWarning("[菜单与参数同步] 字体准备失败：" + ex.Message); }
    }

    // 体检：这个字体到底能不能画中文。
    // 刚导入完的字体资产有一小段时间读不到字形，这时宁可判为不可用、退回下一个候选，
    // 也不要把它画成一屏方块。
    private static bool LooksUsable(Font f)
    {
        if (f == null) return false;
        const string probe = "删确层动";
        int ok = 0;
        foreach (char c in probe) if (SafeHasChar(f, c)) ok++;
        return ok >= 3;
    }

    private static bool SafeHasChar(Font f, char c)
    {
        try { return f != null && f.HasCharacter(c); }
        catch { return true; }
    }

    // 这个字体能不能把一个字符串里的字全部画出来（缺一个都不算）
    private static bool CoversAll(Font f, string s)
    {
        if (f == null) return false;
        if (string.IsNullOrEmpty(s)) return true;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\n' || c == '\r' || c == ' ' || c == '\t') continue;
            if (!SafeHasChar(f, c)) return false;
        }
        return true;
    }

    // 在工程里按文件名找字体（不挑目录）。
        // 只读取、不修改字体的导入设置（避免 fontTextureCase / SaveAndReimport 污染版本控制）。
        private static Font FindProjectFont(string keyword)
        {
            try
            {
                foreach (string guid in AssetDatabase.FindAssets("t:Font"))
                {
                    string p = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(p)) continue;

                    string n = Path.GetFileNameWithoutExtension(p);
                    if (n.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) continue;

                    var f = AssetDatabase.LoadAssetAtPath<Font>(p);
                    if (f != null) return f;
                }
            }
        catch (Exception ex)
        {
            Debug.LogWarning("[菜单与参数同步] 扫描工程字体失败：" + ex.Message);
        }
        return null;
    }

    // 内置字集：思源宋体两套字重（标题 / 横幅 / 按钮用 Heavy，正文用 Regular），
    // 分别子集化后打包进插件。按 GUID 直接加载，不依赖工程 / 系统字体，防止丢失并减小体积。
    private const string BundledHeavyFontGuid = "0417de34f7e74233be6bec4517f3868c";
    private const string BundledRegularFontGuid = "5fa8ea2ea84a4a1483d9911560f44874";

    private static Font FindBundledFont(string guid)
    {
        try
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) return null;
            return AssetDatabase.LoadAssetAtPath<Font>(path);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[菜单与参数同步] 加载内置字集失败：" + ex.Message);
            return null;
        }
    }

    // ══ 标题 / 横幅 / 按钮：思源宋体 Heavy（特粗）══════
    private static Font ResolveDisplayFont()
    {
        if (_displayFont != null) return _displayFont;

        // 1) 优先内置 Heavy 字集
        var bundled = FindBundledFont(BundledHeavyFontGuid);
        if (bundled != null && LooksUsable(bundled))
        {
            _displayFont = bundled;
            return bundled;
        }

        // 2) 兜底：工程内思源宋体 Heavy → 系统思源 / 黑体
        var f = FindProjectFont("SourceHanSerifSC-Heavy");
        if (f == null) f = FindProjectFont("Source Han Serif SC Heavy");
        if (f == null) f = FindProjectFont("SourceHanSerif");
        if (f != null && LooksUsable(f)) { _displayFont = f; return f; }

        try
        {
            var os = Font.CreateDynamicFontFromOSFont(
                new[] { "Source Han Serif SC Heavy", "Source Han Serif SC", "SimHei", "Microsoft YaHei" }, 120);
            if (os != null && LooksUsable(os)) { _displayFont = os; return os; }
        }
        catch { }

        _displayFont = ResolveFallbackFont();
        return _displayFont;
    }

    // ══ 正文：思源宋体 Regular ══════
    private static Font ResolveBodyFont()
    {
        if (_bodyFont != null) return _bodyFont;

        // 1) 优先内置 Regular 字集
        var bundled = FindBundledFont(BundledRegularFontGuid);
        if (bundled != null && LooksUsable(bundled))
        {
            _bodyFont = bundled;
            return bundled;
        }

        // 2) 兜底：工程内思源宋体 Regular → 系统思源 / 雅黑
        var f = FindProjectFont("SourceHanSerifSC-Regular");
        if (f == null) f = FindProjectFont("Source Han Serif SC Regular");
        if (f == null) f = FindProjectFont("SourceHanSerif");
        if (f != null && LooksUsable(f)) { _bodyFont = f; return f; }

        try
        {
            var os = Font.CreateDynamicFontFromOSFont(
                new[] { "Source Han Serif SC Regular", "Source Han Serif SC", "Microsoft YaHei", "SimHei" }, 120);
            if (os != null && LooksUsable(os)) { _bodyFont = os; return os; }
        }
        catch { }

        _bodyFont = ResolveFallbackFont();
        return _bodyFont;
    }

    // 最终兜底：系统雅黑 / 黑体（思源宋体找不到时才用）
    private static Font ResolveFallbackFont()
    {
        try
        {
            var fb = Font.CreateDynamicFontFromOSFont(
                new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Noto Sans CJK SC" }, 120);
            return LooksUsable(fb) ? fb : null;
        }
        catch { return null; }
    }

    // 横幅与标题 / 按钮共用 Heavy 字重
    private static Font ResolveBannerFont()
    {
        var f = ResolveDisplayFont();
        _bannerFont = f;
        _bannerFontIsHeavy = true;   // 思源 Heavy 本身特粗，不再叠 Bold
        return f;
    }

    private static string ChoiceWord(ExprConflictChoice c)
    {
        switch (c)
        {
            case ExprConflictChoice.Delete: return "删除";
            case ExprConflictChoice.Rename: return "重命名";
            case ExprConflictChoice.Merge: return "融合";
            default: return "";
        }
    }

    private static string ChoiceProceedLabel(ExprConflictChoice c)
    {
        switch (c)
        {
            case ExprConflictChoice.Delete: return "删除旧资产并重新生成";
            case ExprConflictChoice.Rename: return "另起新名字并生成 / 挂到 Descriptor";
            case ExprConflictChoice.Merge: return "融合到已有资产";
            default: return "执行";
        }
    }

    private static string DescribeChoice(ExprConflictChoice c)
    {
        switch (c)
        {
            case ExprConflictChoice.Delete:
                return "<size=15><color=#FF9A8F><b>删除</b></color>：直接删掉<b>输出文件夹内</b>已有的菜单 / 参数资产（<b>不备份、不可恢复</b>）后重新生成；若 Descriptor 原指向文件夹外菜单 / 参数，则继续沿用并合入本次内容（不改挂）。</size>";
            case ExprConflictChoice.Rename:
                return "<size=15><color=#9FD8FF><b>重命名</b></color>：旧资产一个字节都不动；本次生成的菜单 / 参数（含总菜单 / 续页）自动加 <b>_1、_2…</b> 编号并改挂到 Descriptor；原文件夹外资产将<b>不再被 Avatar 引用</b>。</size>";
            case ExprConflictChoice.Merge:
            default:
                return "<size=15><color=#FFD27A><b>融合</b></color>：保留已有菜单 / 参数里的内容，把本次识别到的参数与平铺形态键项合并进去；只重建可确认为本工具生成的旧控件，并<b>清理不再被引用的当前 Avatar 自有续页</b>（PageN / AutoPageN / Main）。</size>";
        }
    }

    // 长按确认：用绝对时间戳判定，不依赖「这一帧有没有重绘」。
    // 即使模态窗口在按住期间一帧都不刷新，松手时按真实时长结算也能通过。
    private void DrawHoldButton(bool unlocked)
    {
        string label = unlocked
            ? $"按住 {ctx.HoldSeconds:0.0} 秒：{ChoiceProceedLabel(selected)}"
            : "未完成前两步，确认键锁定";

        var rect = GUILayoutUtility.GetRect(new GUIContent(label), _btn,
            GUILayout.Height(62f), GUILayout.ExpandWidth(true));

        double now = EditorApplication.timeSinceStartup;

        EditorGUI.DrawRect(rect, unlocked
            ? new Color(0.34f, 0.045f, 0.045f, 1f)
            : new Color(0.10f, 0.08f, 0.08f, 1f));

        DrawBorder(rect, unlocked
            ? new Color(1f, 0.28f, 0.24f, 1f)
            : new Color(0.3f, 0.22f, 0.22f, 1f), 2f);

        if (!unlocked)
        {
            holding = false;
            hold = 0f;
            GUI.Label(rect, label, _centerBig);
            return;
        }

        var e = Event.current;

        if (e.type == EventType.MouseDown && rect.Contains(e.mousePosition))
        {
            holding = true;
            holdStart = now;
            hold = 0f;
            e.Use();
        }

        if (holding)
        {
            hold = (float)(now - holdStart);

            if (e.type == EventType.MouseUp)
            {
                // 松手结算：只按真实按住时长算，中途没重绘、松手时鼠标飘出去都不影响
                if (hold >= ctx.HoldSeconds)
                    pending = selected;
                holding = false;
                hold = 0f;
            }
            else if (hold >= ctx.HoldSeconds && !Input.GetMouseButton(0))
            {
                // 够时长但鼠标还按着时先不关：窗口在按住状态下被销毁，
                // Unity 会把这个「热控件」留在已死的窗口上，下层窗口就收不到鼠标事件了
                pending = selected;
            }
            else
            {
                Repaint();
            }
        }

        float p = Mathf.Clamp01(hold / Mathf.Max(0.1f, ctx.HoldSeconds));
        if (holding && p > 0f)
        {
            EditorGUI.DrawRect(new Rect(rect.x + 2f, rect.y + 2f,
                (rect.width - 4f) * p, rect.height - 4f),
                new Color(1f, 0.15f, 0.12f, 0.55f));
        }

        GUI.Label(rect, holding
            ? $"别松手… {Mathf.Clamp(hold, 0f, ctx.HoldSeconds):0.0}s"
            : label, _centerBig);
    }

    private void DrawList(List<string> items, Color color)
    {
        int limit = showFull ? items.Count : Mathf.Min(items.Count, 8);
        string hex = ColorUtility.ToHtmlStringRGB(color);
        for (int i = 0; i < limit; i++)
        {
            string name = items[i];
            GUILayout.Label($"<size=14><color=#{hex}>  ▪ {name}</color></size>", _rich);
        }
        if (items.Count > 8)
        {
            if (!showFull)
            {
                if (GUILayout.Button($"展开其余 {items.Count - 8} 项", EditorStyles.miniButton))
                    showFull = true;
            }
            else
            {
                if (GUILayout.Button("收起", EditorStyles.miniButton))
                    showFull = false;
            }
        }
    }

    private void DrawHazard(Rect r, double t, float speed)
    {
        if (_hazard == null)
        {
            EditorGUI.DrawRect(r, new Color(0.55f, 0.06f, 0.06f, 1f));
            return;
        }
        float off = Mathf.Repeat((float)(t * speed), 1f);
        GUI.DrawTextureWithTexCoords(r, _hazard, new Rect(off, 0f, r.width / 48f, 1f), true);
    }

    private static void DrawRule(Color c, float h)
    {
        var r = GUILayoutUtility.GetRect(1f, h, GUILayout.ExpandWidth(true), GUILayout.Height(h));
        EditorGUI.DrawRect(new Rect(r.x, r.y, r.width, h), c);
    }

    private static void DrawBorder(Rect r, Color c, float w)
    {
        EditorGUI.DrawRect(new Rect(r.x, r.y, r.width, w), c);
        EditorGUI.DrawRect(new Rect(r.x, r.yMax - w, r.width, w), c);
        EditorGUI.DrawRect(new Rect(r.x, r.y, w, r.height), c);
        EditorGUI.DrawRect(new Rect(r.xMax - w, r.y, w, r.height), c);
    }

    private void EnsureStyles()
    {
        // 正文用思源宋体 Regular，标题 / 面板标题 / 按钮用思源宋体 Heavy；
        // 内置字集按 GUID 优先加载，找不到时回退工程内 / 系统字体
        var font = ResolveBodyFont();
        var display = ResolveDisplayFont();

        // 字体换了就重建样式（否则会一直用上一次解析出来的旧字体）
        if (_rich != null && ReferenceEquals(_rich.font, font) && ReferenceEquals(_richHeavy.font, display))
            return;

        _rich = new GUIStyle(EditorStyles.label)
        {
            font = font,
            richText = true,
            wordWrap = true,
            fontSize = 15,
            padding = new RectOffset(0, 0, 0, 0),
            margin = new RectOffset(0, 0, 4, 4)
        };
        _rich.normal.textColor = new Color(0.88f, 0.83f, 0.83f, 1f);

        // 标题 / 面板标题 / 步骤标题用它：真·特粗，且不缺字
        _richHeavy = new GUIStyle(_rich)
        {
            font = display,
            fontStyle = FontStyle.Normal,   // Heavy 已经足够粗，再叠 Bold 会糊
            margin = new RectOffset(0, 0, 0, 0)
        };
        _richHeavy.normal.textColor = _rich.normal.textColor;

        _headline = new GUIStyle(_richHeavy)
        {
            fontSize = 30
        };

        _centerBig = new GUIStyle(EditorStyles.boldLabel)
        {
            font = display,
            fontStyle = FontStyle.Normal,
            richText = true,
            alignment = TextAnchor.MiddleCenter,
            fontSize = 16,
            wordWrap = true
        };
        _centerBig.normal.textColor = new Color(1f, 0.86f, 0.86f, 1f);

        _btn = new GUIStyle(GUIStyle.none) { margin = new RectOffset(0, 0, 0, 0) };

        _cancelBtn = new GUIStyle(GUI.skin.button)
        {
            font = display,
            fontSize = 16,
            fontStyle = FontStyle.Normal
        };
        _cancelBtn.normal.textColor = new Color(0.75f, 0.95f, 0.8f, 1f);

        // 释放上一轮创建的自绘贴图，避免切换字体/重建样式时泄漏
        DestroyStyleBackgrounds();
        DestroyTexture(ref _vignette);
        DestroyTexture(ref _hazard);

        _panelRed = MakePanel(new Color(0.16f, 0.03f, 0.035f, 0.96f), new Color(0.85f, 0.16f, 0.14f, 0.9f), 14);
        _panelAmber = MakePanel(new Color(0.13f, 0.09f, 0.03f, 0.96f), new Color(0.85f, 0.6f, 0.18f, 0.9f), 14);
        _panelDark = MakePanel(new Color(0.09f, 0.08f, 0.08f, 0.96f), new Color(0.3f, 0.27f, 0.27f, 0.9f), 14);

        _vignette = MakeVignette();
        _hazard = MakeHazard();
    }

    private static void DestroyTexture(ref Texture2D tex)
    {
        if (tex == null) return;
        try { UnityEngine.Object.DestroyImmediate(tex); } catch { }
        tex = null;
    }

    private static void DestroyStyleBackgrounds()
    {
        var panels = new[] { _panelRed, _panelAmber, _panelDark };
        for (int i = 0; i < panels.Length; i++)
        {
            if (panels[i] == null || panels[i].normal == null) continue;
            var bg = panels[i].normal.background;
            if (bg != null)
            {
                try { UnityEngine.Object.DestroyImmediate(bg); } catch { }
                panels[i].normal.background = null;
            }
        }
    }

    private static GUIStyle MakePanel(Color fill, Color border, int padding)
    {
        var st = new GUIStyle(GUIStyle.none);
        st.normal.background = MakeBorderTex(fill, border);
        st.border = new RectOffset(5, 5, 5, 5);
        st.padding = new RectOffset(padding, padding, padding, padding);
        st.margin = new RectOffset(0, 0, 6, 6);
        return st;
    }

    private static Texture2D MakeBorderTex(Color fill, Color border)
    {
        const int s = 12;
        var t = new Texture2D(s, s, TextureFormat.RGBA32, false);
        var px = new Color32[s * s];
        Color32 f = fill, b = border;
        for (int y = 0; y < s; y++)
            for (int x = 0; x < s; x++)
            {
                bool edge = x == 0 || y == 0 || x == s - 1 || y == s - 1;
                px[y * s + x] = edge ? b : f;
            }
        t.SetPixels32(px);
        t.Apply();
        t.filterMode = FilterMode.Point;
        t.wrapMode = TextureWrapMode.Clamp;
        t.hideFlags = HideFlags.HideAndDontSave;
        return t;
    }

    private static Texture2D MakeVignette()
    {
        const int s = 256;
        var t = new Texture2D(s, s, TextureFormat.RGBA32, false);
        var px = new Color32[s * s];
        for (int y = 0; y < s; y++)
            for (int x = 0; x < s; x++)
            {
                float nx = (x + 0.5f) / s * 2f - 1f;
                float ny = (y + 0.5f) / s * 2f - 1f;
                float d = Mathf.Clamp01(Mathf.Sqrt(nx * nx + ny * ny) / 1.35f);
                float v = Mathf.Pow(d, 2.4f);
                float r = Mathf.Lerp(0.035f, 0.42f, v);
                float g = Mathf.Lerp(0.014f, 0.028f, v);
                float b = Mathf.Lerp(0.016f, 0.032f, v);
                px[y * s + x] = new Color32((byte)(r * 255f), (byte)(g * 255f), (byte)(b * 255f), 255);
            }
        t.SetPixels32(px);
        t.Apply();
        t.wrapMode = TextureWrapMode.Clamp;
        t.filterMode = FilterMode.Bilinear;
        t.hideFlags = HideFlags.HideAndDontSave;
        return t;
    }

    private static Texture2D MakeHazard()
    {
        const int s = 48;
        var t = new Texture2D(s, s, TextureFormat.RGBA32, false);
        t.wrapMode = TextureWrapMode.Repeat;
        t.filterMode = FilterMode.Bilinear;
        var px = new Color32[s * s];
        Color32 dark = new Color(0.06f, 0.03f, 0.03f, 1f);
        Color32 red = new Color(0.72f, 0.08f, 0.09f, 1f);
        for (int y = 0; y < s; y++)
            for (int x = 0; x < s; x++)
            {
                int band = ((x + y) / 12) % 2;
                px[y * s + x] = band == 0 ? red : dark;
            }
        t.SetPixels32(px);
        t.Apply();
        t.hideFlags = HideFlags.HideAndDontSave;
        return t;
    }
}
}
