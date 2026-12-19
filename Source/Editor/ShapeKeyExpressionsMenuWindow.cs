// ============================================================================
//  ShapeKeyExpressionsMenuWindow.cs —— 独立编辑器窗口
//
//  菜单入口：Tools > VRChat 表达式菜单与参数生成器
//
//  这是一个独立插件：不依赖、不修改 «形态键开关动画生成器»。
//  接入方式与 v4 保持一致：
//    · 自动识别 Avatar 的 FX 来源 = Descriptor 的 FX 槽 + layerType == FX 的 MA Merge Animator；
//      多个来源会聚合扫描；Gesture / Action 的 Merge Animator 和普通 Animator 组件不自动采信。
//    · 菜单 / 参数直写 Descriptor 当前指向的 VRCExpressionParameters / VRCExpressionsMenu
//      （不创建 ModularAvatarParameters / ModularAvatarMenuInstaller）。
//
//  用法：
//    1. 拖入 Avatar（或其子物体）
//    2. 保持“自动识别 FX 来源”，或手动指定一个 Controller
//    3. 选择输出文件夹，点“生成 / 同步菜单与参数”
//
//  之后的“整合器”插件可以不开这个窗口，直接调用同命名空间下的
//  ShapeKeyExpressionsTool.ScanController / ScanControllers / ScanAvatar / Sync / SyncFromAvatar。
// ============================================================================

using UnityEngine;
using UnityEditor;
using UnityEditor.Animations;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VrcExpressionMenuGenerator
{
    public class ShapeKeyExpressionsMenuWindow : EditorWindow
    {
        [SerializeField] private GameObject targetObject;
        [SerializeField] private AnimatorController controller; // 仅手动指定模式使用
        [SerializeField] private bool useManualController;
        [SerializeField] private string outputFolder = "Assets/ShapeKeyExpressions";
        [SerializeField] private ExprConflictAction conflictAction = ExprConflictAction.Merge;
        [SerializeField] private bool showPreview = true;

        private VRCAvatarDescriptor descriptor;
        private readonly List<FxControllerSource> discoveredSources = new List<FxControllerSource>();
        private List<MenuParamGroupSpec> scannedGroups = new List<MenuParamGroupSpec>();
        private readonly List<string> scanSkippedLayers = new List<string>();
        private string scanMessage = "";
        private string lastMainMenuMark = "";
        private Vector2 scrollPos;
        private bool scanDirty = true;
        private bool runRequested;
        private bool showSkippedLayers;

        [MenuItem("Tools/VRChat 表达式菜单与参数生成器")]
        public static void Open()
        {
            var w = GetWindow<ShapeKeyExpressionsMenuWindow>();
            w.titleContent = new GUIContent("菜单与参数生成器");
            w.minSize = new Vector2(480f, 560f);
            w.Show();
        }

        private void OnEnable()
        {
            scanDirty = true;
        }

        private void OnGUI()
        {
            // 生成流程里会弹模态窗，绝不在 GUI 事件里执行，交给 delayCall
            if (runRequested)
            {
                runRequested = false;
                EditorApplication.delayCall += RunSyncDeferred;
                return;
            }

            scrollPos = EditorGUILayout.BeginScrollView(scrollPos);

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("VRChat 表达式菜单与参数生成器（独立插件）", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "直写 Descriptor（与 v4 一致）：菜单 / 参数合并进 Descriptor 当前指向的资产。\n" +
                "MA 只作为 FX 来源参与控制器识别（只认 layerType = FX 的 Merge Animator）；\n" +
                "本插件不会创建 ModularAvatarParameters / ModularAvatarMenuInstaller，也不改动画与 Controller。",
                MessageType.Info);

            // ── 步骤 1：选择 Avatar ────────────────────────────────────────
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("步骤 1：选择目标 Avatar", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            targetObject = (GameObject)EditorGUILayout.ObjectField(
                "Avatar（根物体或任意子物体）", targetObject, typeof(GameObject), true);
            if (EditorGUI.EndChangeCheck())
            {
                scanDirty = true;
            }
            descriptor = targetObject != null ? targetObject.GetComponentInParent<VRCAvatarDescriptor>() : null;

            if (targetObject == null)
            {
                EditorGUILayout.HelpBox("请先选择场景里的 Avatar。", MessageType.None);
            }
            else if (descriptor == null)
            {
                EditorGUILayout.HelpBox("所选物体及其父级上没有 VRCAvatarDescriptor。", MessageType.Warning);
            }
            else
            {
                EditorGUILayout.BeginVertical("box");
                EditorGUILayout.LabelField("Descriptor：" + descriptor.name, EditorStyles.miniBoldLabel);
                EditorGUILayout.LabelField(
                    "Parameters：" + DescribeAsset(descriptor.expressionParameters,
                        "ShapeKeyExpressionParameters.asset"),
                    EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField(
                    "Menu：" + DescribeAsset(descriptor.expressionsMenu,
                        "ShapeKeyExpressionsMenu_" + ShapeKeyExpressionsTool.SafeDescriptorName(descriptor) + ".asset"),
                    EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.EndVertical();
            }

            // ── 步骤 2：FX Controller 来源 ─────────────────────────────────
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("步骤 2：FX AnimatorController 来源", EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            useManualController = EditorGUILayout.ToggleLeft(
                "手动指定 Controller（不勾选 = 自动读取 Avatar 的 FX 来源并聚合）", useManualController);
            if (EditorGUI.EndChangeCheck()) scanDirty = true;

            if (useManualController)
            {
                EditorGUI.BeginChangeCheck();
                controller = (AnimatorController)EditorGUILayout.ObjectField(
                    "Controller（手动指定）", controller, typeof(AnimatorController), false);
                if (EditorGUI.EndChangeCheck()) scanDirty = true;
            }
            else
            {
                controller = null;
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("重新扫描 FX 来源"))
                    scanDirty = true;
                EditorGUILayout.EndHorizontal();
            }

            if (scanDirty) Rescan();

            if (!useManualController)
            {
                if (descriptor != null)
                {
                    if (discoveredSources.Count == 0)
                    {
                        EditorGUILayout.HelpBox(
                            "未在 Avatar 上找到可用的 FX 来源（Descriptor FX 槽为空，且没有 layerType = FX 的 MA Merge Animator）。\n" +
                            "可以勾选“手动指定 Controller”手动选一个。",
                            MessageType.Warning);
                    }
                    else
                    {
                        EditorGUILayout.BeginVertical("box");
                        EditorGUILayout.LabelField("自动识别到的 FX 来源（" + discoveredSources.Count + " 个）：", EditorStyles.miniBoldLabel);
                        for (int i = 0; i < discoveredSources.Count; i++)
                        {
                            var s = discoveredSources[i];
                            if (s == null || s.controller == null) continue;
                            string line = "· " + s.controller.name + "   ←   " + s.source;
                            if (!string.IsNullOrEmpty(s.location)) line += " @ " + s.location;
                            EditorGUILayout.LabelField(line, EditorStyles.wordWrappedMiniLabel);
                        }
                        EditorGUILayout.EndVertical();
                    }
                }
            }

            EditorGUILayout.HelpBox(
                "自动识别规则（与 v4 挂载方式一致）：\n" +
                "1) Descriptor 的 FX 槽；\n" +
                "2) Avatar 层级里 layerType = FX 的 Modular Avatar Merge Animator。\n" +
                "多个来源会一起扫描并合并成同一份参数组；Gesture / Action 等非 FX 合并器、普通 Animator 组件不会自动采信。\n" +
                "开关层识别规则：Layer 内有 Off / On 两个状态，Off→On 条件是 Int 参数 Equals(数值)，On→Off 是 NotEqual(同一数值)。",
                MessageType.None);

            // ── 步骤 3：输出文件夹 ─────────────────────────────────────────
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("步骤 3：输出文件夹", EditorStyles.boldLabel);

            // 已有同类资产时的解决方式（下拉菜单放在输出文件夹选择上面）
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("已有同类资产时", GUILayout.Width(110f));
            string[] conflictOptions = { "删除", "融合", "重命名" };
            int conflictIndex = conflictAction == ExprConflictAction.Delete ? 0
                : (conflictAction == ExprConflictAction.Rename ? 2 : 1);
            EditorGUI.BeginChangeCheck();
            int nextConflict = EditorGUILayout.Popup(conflictIndex, conflictOptions);
            if (EditorGUI.EndChangeCheck())
            {
                conflictAction = nextConflict == 0 ? ExprConflictAction.Delete
                    : (nextConflict == 1 ? ExprConflictAction.Merge : ExprConflictAction.Rename);
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.LabelField(DescribeConflictAction(conflictAction), EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space(4);

            EditorGUILayout.BeginHorizontal();
            outputFolder = EditorGUILayout.TextField("输出文件夹", outputFolder);
            if (GUILayout.Button("浏览", GUILayout.Width(60)))
                EditorApplication.delayCall += BrowseOutputFolder;
            EditorGUILayout.EndHorizontal();

            // ── 扫描结果预览 ─────────────────────────────────────────────
            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField("识别结果预览", EditorStyles.boldLabel);

            int totalItems = 0;
            for (int i = 0; i < scannedGroups.Count; i++) totalItems += scannedGroups[i].values.Count;

            bool hasController = useManualController ? controller != null : discoveredSources.Count > 0;
            if (!hasController)
            {
                EditorGUILayout.HelpBox(
                    useManualController
                        ? "尚未选择手动的 Controller。没有识别到形态键参数组时不会生成空资产，也不会改动 Descriptor。"
                        : "尚未识别到 FX 来源。没有识别到形态键参数组时不会生成空资产，也不会改动 Descriptor。",
                    MessageType.None);
            }
            else if (scannedGroups.Count == 0)
            {
                EditorGUILayout.HelpBox(
                    "已扫描 FX 来源，但没有识别到形态键开关层（Off / On + Int Equals / NotEqual）。\n" +
                    "可能是 FX 来源里还没有由形态键开关动画生成器生成的控制器，或者还没生成完。\n" +
                    "此时不会创建空菜单 / 空参数资产，也不会改动 Descriptor；请先完成动画生成后再同步。",
                    MessageType.Warning);
            }
            else
            {
                EditorGUILayout.LabelField($"识别到 {scannedGroups.Count} 组参数 / {totalItems} 个开关项：", EditorStyles.boldLabel);
                showPreview = EditorGUILayout.Foldout(showPreview, "展开查看分组明细", true);
                if (showPreview)
                {
                    EditorGUILayout.BeginVertical("box");
                    for (int i = 0; i < scannedGroups.Count; i++)
                    {
                        var g = scannedGroups[i];
                        EditorGUILayout.LabelField(
                            $"{g.paramName}（{g.values.Count + 1} 项，含 0 值关闭项）", EditorStyles.miniBoldLabel);
                        EditorGUI.indentLevel++;
                        EditorGUILayout.LabelField($"{g.paramName}  →  0（关闭 / 复位）", EditorStyles.miniLabel);
                        for (int v = 0; v < g.values.Count; v++)
                        {
                            var item = g.values[v];
                            EditorGUILayout.LabelField($"{item.label}  →  {item.value}", EditorStyles.miniLabel);
                        }
                        EditorGUI.indentLevel--;
                    }
                    EditorGUILayout.EndVertical();
                }
            }

            if (scanSkippedLayers.Count > 0)
            {
                showSkippedLayers = EditorGUILayout.Foldout(
                    showSkippedLayers,
                    $"未识别为形态键开关层的 Layer：{scanSkippedLayers.Count} 个（点击展开）",
                    true);
                if (showSkippedLayers)
                {
                    EditorGUI.indentLevel++;
                    int limit = Mathf.Min(scanSkippedLayers.Count, 40);
                    for (int i = 0; i < limit; i++)
                        EditorGUILayout.LabelField("· " + scanSkippedLayers[i], EditorStyles.miniLabel);
                    if (scanSkippedLayers.Count > limit)
                        EditorGUILayout.LabelField($"……其余 {scanSkippedLayers.Count - limit} 个未列出", EditorStyles.miniLabel);
                    EditorGUI.indentLevel--;
                }
            }

            if (!string.IsNullOrEmpty(scanMessage))
                EditorGUILayout.HelpBox(scanMessage, MessageType.None);

            EditorGUILayout.Space(8);
            EditorGUILayout.HelpBox(
                "点击后会（与 v4 一样直写 Descriptor，菜单按你的平铺习惯输出）：\n" +
                "· 把识别到的 Int 参数合并进 VRCExpressionParameters（没有就新建并挂上；已有参数保留）；\n" +
                "· 直接在根菜单平铺形态键 Toggle：每组参数先放「参数名 = 0」关闭 / 复位项，再按数值升序放各形态键，不额外套「形态键」子菜单；\n" +
                "· 保留根菜单其它原有控件（如 GoGoLoco），形态键项插在原有 SubMenu 之前；每页超过 8 格时用「下一页」续页；\n" +
                "· 仅在根菜单已被原有 8 个控件占满时，才自动套一层总菜单「原有菜单 + 形态键」。\n" +
                "注意：不会把 MA Parameters / MA Menu Installer 在构建时追加的内容算进 256 位预算或根菜单格数。",
                MessageType.Info);

            if (!string.IsNullOrEmpty(lastMainMenuMark))
            {
                EditorGUILayout.Space(4);
                EditorGUILayout.HelpBox("★ 主菜单（挂载目标，请认准它）★\n" + lastMainMenuMark, MessageType.Warning);
            }

            GUI.enabled = descriptor != null && scannedGroups.Count > 0;
            if (GUILayout.Button("生成 / 同步菜单与参数", GUILayout.Height(40)))
            {
                runRequested = true;
                GUIUtility.ExitGUI();
            }
            GUI.enabled = true;
            if (descriptor != null && scannedGroups.Count == 0)
                EditorGUILayout.HelpBox("按钮已锁定：当前没有识别到可写入的形态键参数组（不会生成空资产）。", MessageType.None);

            EditorGUILayout.EndScrollView();
        }

        private static string DescribeAsset(UnityEngine.Object asset, string fallbackFileName)
        {
            if (asset == null) return "未配置 → 将新建 " + fallbackFileName;
            string path = AssetDatabase.GetAssetPath(asset);
            return asset.name + (string.IsNullOrEmpty(path) ? "" : "（" + path + "）");
        }

        private void Rescan()
        {
            scanDirty = false;
            discoveredSources.Clear();
            scannedGroups = new List<MenuParamGroupSpec>();
            scanSkippedLayers.Clear();

            if (useManualController)
            {
                scannedGroups = ShapeKeyExpressionsTool.ScanController(controller);
                if (controller == null)
                {
                    scanMessage = "未选择手动指定的 Controller。";
                    return;
                }
                scanSkippedLayers.AddRange(ShapeKeyExpressionsTool.ScanUnrecognizedLayers(new[] { controller }));
                int total = 0;
                for (int i = 0; i < scannedGroups.Count; i++) total += scannedGroups[i].values.Count;
                scanMessage = "已扫描手动指定的「" + controller.name + "」：" + scannedGroups.Count + " 组参数 / " + total + " 个开关项。";
                return;
            }

            if (descriptor == null)
            {
                scanMessage = targetObject == null ? "未选择 Avatar。" : "所选物体及其父级上没有 VRCAvatarDescriptor。";
                return;
            }

            var sources = ShapeKeyExpressionsTool.FindFxControllerSources(descriptor);
            var controllers = new List<AnimatorController>();
            var sb = new StringBuilder();
            for (int i = 0; i < sources.Count; i++)
            {
                if (sources[i] == null || sources[i].controller == null) continue;
                discoveredSources.Add(sources[i]);
                controllers.Add(sources[i].controller);
                if (sb.Length > 0) sb.Append("、");
                sb.Append(sources[i].controller.name);
                sb.Append("（").Append(sources[i].source).Append("）");
            }

            scannedGroups = ShapeKeyExpressionsTool.ScanControllers(controllers);
            scanSkippedLayers.AddRange(ShapeKeyExpressionsTool.ScanUnrecognizedLayers(controllers));
            int totalItems = 0;
            for (int i = 0; i < scannedGroups.Count; i++) totalItems += scannedGroups[i].values.Count;

            if (discoveredSources.Count == 0)
            {
                scanMessage = "未找到 FX 槽或 layerType = FX 的 MA Merge Animator Controller。";
            }
            else
            {
                scanMessage = "已扫描 " + discoveredSources.Count + " 个 FX 来源（" + sb + "）：共识别 " +
                              scannedGroups.Count + " 组参数 / " + totalItems + " 个开关项。";
            }
        }

        private void BrowseOutputFolder()
        {
            string abs = EditorUtility.SaveFolderPanel("选择输出文件夹", "Assets", "");
            if (string.IsNullOrEmpty(abs)) return;

            abs = abs.Replace("\\", "/");
            string projectRoot = Application.dataPath.Replace("\\", "/");
            if (projectRoot.EndsWith("/Assets", StringComparison.OrdinalIgnoreCase))
                projectRoot = projectRoot.Substring(0, projectRoot.Length - "/Assets".Length);

            if (abs == projectRoot)
                outputFolder = "Assets";
            else if (abs.StartsWith(projectRoot + "/", StringComparison.OrdinalIgnoreCase))
                outputFolder = abs.Substring(projectRoot.Length + 1);
            else
                EditorUtility.DisplayDialog("提示", "请选择项目 Assets 内的路径。", "确定");
        }

        private static string DescribeConflictAction(ExprConflictAction action)
        {
            switch (action)
            {
                case ExprConflictAction.Delete:
                    return "删除：输出文件夹内有同类菜单 / 参数时，直接删掉旧资产（不备份）再重新生成；若 Descriptor 原指向文件夹外的菜单 / 参数，则继续沿用并合并，不切断原有内容。";
                case ExprConflictAction.Rename:
                    return "重命名：所有旧资产不动，本次生成的菜单 / 参数（包括总菜单 / 续页）自动加 _1、_2… 编号后改挂到 Descriptor；若原指向文件夹外资产，原资产将不再被 Avatar 引用。";
                case ExprConflictAction.Merge:
                default:
                    return "融合：保留已有资产里的内容，把本次识别到的参数与形态键项合并进去（默认）；只重建可确认为本工具生成的旧控件，并清理不再被引用的当前 Avatar 自有续页。";
            }
        }

        // 输出文件夹内或 Descriptor 引用处已有同类资产时弹出高危确认窗；确认主窗口下拉菜单里已选的策略或取消。
        private static ExprConflictChoice PromptConflictChoice(
            ExistingExprAssets existing, string folder, ExprConflictAction action, int ownControlsToRemove)
        {
            var c = new ExprConflictContext();
            c.Headline = existing.HasInFolder
                ? "输出文件夹里已经有菜单 / 参数资产"
                : "Descriptor 当前引用了文件夹外的菜单 / 参数资产";
            c.BannerText = "非常事態";
            c.DefaultChoice = action == ExprConflictAction.Delete
                ? ExprConflictChoice.Delete
                : (action == ExprConflictAction.Rename ? ExprConflictChoice.Rename : ExprConflictChoice.Merge);
            c.BodyRich =
                "<size=15><color=#E8E8E8>输出文件夹 <b>" + folder + "</b>" +
                (existing.HasInFolder ? " 内已经存在同类资产" : " 内暂无同类资产，但 Descriptor 当前引用了文件夹外的同类资产") +
                "。\n" +
                "本次同步会同时处理 <b>VRCExpressionsMenu</b> 与 <b>VRCExpressionParameters</b>；\n" +
                "主窗口「步骤 3：输出文件夹」上方已选好的解决方式是：<b>" +
                (c.DefaultChoice == ExprConflictChoice.Delete ? "删除"
                    : (c.DefaultChoice == ExprConflictChoice.Rename ? "重命名" : "融合")) + "</b>。\n" +
                "请核对下方说明，再依次完成三步解锁；要改方案请先取消/关窗，回到主窗口下拉菜单修改。\n\n" +
                "<b>删除</b>：只删输出文件夹里的同类资产（不备份、不可恢复）再重新生成；Descriptor 原指向的文件夹外菜单 / 参数会继续沿用并合入本次内容，不删除、不改挂；\n" +
                "<b>融合</b>：保留已有内容并把本次参数与形态键项合并进去，可确认为本工具生成的旧控件会被重建" +
                (ownControlsToRemove > 0 ? "（本次预计 " + ownControlsToRemove + " 个）" : "") + "，其它自定义控件保留；<b>会清理输出文件夹里不再被新菜单树引用的当前 Avatar 自有续页</b>（PageN / AutoPageN / Main）；\n" +
                "<b>重命名</b>：旧资产（含旧总菜单 / 续页）一个字节不动，本次生成的所有新资产自动加 _1、_2… 编号并改挂到 Descriptor；原 Descriptor 指向的文件夹外资产将不再被 Avatar 引用。</color></size>";
            c.DangerTitle = "已有同类资产清单";
            c.DangerNote = existing.HasInFolder
                ? "选「删除」会把输出文件夹内的资产直接删掉且不备份；「重命名」不删除任何旧资产；「融合」不会删除清单里的现有根菜单 / 参数表或用户控件，但会清理输出文件夹中不再被新菜单树引用的当前 Avatar 自有续页（PageN / AutoPageN / Main）。文件夹外资产不会被删除，删除模式会沿用并合并它，重命名模式会改挂并停止引用它。"
                : "以下资产位于输出文件夹之外：本次不会删除文件本身；「删除」会继续沿用并合并它们；「融合」会就地修改它们；「重命名」会新建并改挂，原外部资产不再被 Avatar 引用。";
            for (int i = 0; i < existing.menuPaths.Count; i++)
                c.DangerItems.Add("菜单  " + existing.menuPaths[i] + "  （输出文件夹内）");
            for (int i = 0; i < existing.parameterPaths.Count; i++)
                c.DangerItems.Add("参数  " + existing.parameterPaths[i] + "  （输出文件夹内）");
            for (int i = 0; i < existing.externalMenuPaths.Count; i++)
                c.DangerItems.Add("菜单  " + existing.externalMenuPaths[i] + "  （文件夹外）");
            for (int i = 0; i < existing.externalParameterPaths.Count; i++)
                c.DangerItems.Add("参数  " + existing.externalParameterPaths[i] + "  （文件夹外）");

            c.WarnTitle = "选择前的提醒";
            c.WarnNote = "三种方式对菜单与参数同时生效；关闭窗口或点取消 = 不改动任何文件。";
            c.WarnItems.Add("删除：只删输出文件夹内的同类资产；文件夹外资产继续沿用并合并");
            c.WarnItems.Add("融合：保留旧内容；只重建能确认为本工具生成的旧控件" +
                            (ownControlsToRemove > 0 ? "（预计 " + ownControlsToRemove + " 个）" : "（预计 0 个）") +
                            "，并清理当前 Avatar 不再被引用的自有续页");
            c.WarnItems.Add("重命名：旧资产（含总菜单 / 续页）全部不动，新生成物加 _1、_2… 后缀并改挂");
            if (existing.HasExternal)
                c.WarnItems.Add("文件夹外资产：重命名会改挂并停止引用原外部菜单 / 参数；删除 / 融合会沿用并修改它");
            return ExprConflictConfirmWindow.Prompt(c);
        }

        private void RunSyncDeferred()
        {
            if (this == null) return;
            try
            {
                var desc = targetObject != null ? targetObject.GetComponentInParent<VRCAvatarDescriptor>() : null;
                if (desc == null)
                {
                    EditorUtility.DisplayDialog("同步失败", "未在所选物体及其父级上找到 VRCAvatarDescriptor。", "确定");
                    return;
                }

                string folder = (outputFolder ?? "").Trim().Replace("\\", "/").TrimEnd('/');
                if (string.IsNullOrEmpty(folder) || (folder != "Assets" && !folder.StartsWith("Assets/", StringComparison.Ordinal)))
                {
                    EditorUtility.DisplayDialog("同步失败", "输出文件夹必须位于项目 Assets 内。", "确定");
                    return;
                }

                // ── 输出文件夹已有同类资产 / Descriptor 引用文件夹外资产：先弹警告窗，确认主窗口已选的 删除 / 融合 / 重命名 ──
                var existing = ShapeKeyExpressionsTool.FindConflictExprAssets(folder, desc);
                var action = conflictAction;
                if (existing.HasAny)
                {
                    int ownControlsToRemove = action == ExprConflictAction.Merge
                        ? ShapeKeyExpressionsTool.CountOwnControlsToRemove(desc, scannedGroups)
                        : 0;
                    var choice = PromptConflictChoice(existing, folder, action, ownControlsToRemove);
                    if (choice == ExprConflictChoice.Abort)
                    {
                        Debug.Log("[菜单与参数同步] 用户在冲突确认窗里取消，未修改任何资产。");
                        scanDirty = true;
                        Repaint();
                        return;
                    }
                    action = choice == ExprConflictChoice.Delete
                        ? ExprConflictAction.Delete
                        : (choice == ExprConflictChoice.Rename ? ExprConflictAction.Rename : ExprConflictAction.Merge);
                }

                ExprSyncResult result = useManualController
                    ? ShapeKeyExpressionsTool.SyncFromController(desc, controller, folder, action)
                    : ShapeKeyExpressionsTool.SyncFromAvatar(desc, folder, action);

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                // Refresh 可能触发域重载并销毁本窗口；后续 UI 调用前先检查。
                if (this == null) return;

                if (result != null)
                {
                    if (result.menuAsset != null)
                    {
                        Selection.activeObject = result.menuAsset;
                        EditorGUIUtility.PingObject(result.menuAsset);
                    }
                    if (!string.IsNullOrEmpty(result.mainMenuMessage))
                        lastMainMenuMark = result.mainMenuMessage;
                    string title = !result.success
                        ? "菜单与参数同步失败"
                        : (result.warnings.Count > 0 ? "菜单与参数同步完成（有提示）" : "菜单与参数同步完成");
                    EditorUtility.DisplayDialog(title, result.ToDialogText(), "确定");
                    Debug.Log("[菜单与参数同步] " + result.ToLogText());
                }
                if (this == null) return;
                scanDirty = true;
                Repaint();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                EditorUtility.DisplayDialog("同步失败", ex.Message, "确定");
            }
        }
    }
}