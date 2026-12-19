// ============================================================================
//  ShapeKeyExpressionsTool.cs —— 独立的 VRChat 菜单 / 参数生成引擎
//
//  本插件不依赖、不修改「形态键开关动画生成器（ShapeKeyToggleGenerator）」。
//  既可以在独立窗口 ShapeKeyExpressionsMenuWindow 里直接使用，也可以被之后的
//  「整合器」插件通过下面这些 public 接口调用：
//
//    · ShapeKeyExpressionsTool.ScanController(controller)
//      从单个 AnimatorController 里识别「形态键开关」层（每个 Layer 里有 Off/On 两个状态，
//      Off→On 的条件是 Int 参数 Equals(数值)，On→Off 是 NotEqual(数值)），
//      还原成「参数组 → 数值 / 标签」列表。标签取 Layer 名（也就是形态键名）。
//
//    · ShapeKeyExpressionsTool.ScanControllers(controllers) / ScanAvatar(descriptor, out sources)
//      多个 Controller 一起扫描并合并分组（同参数同数值合并标签、同参数不同值合并选项）。
//      ScanAvatar 按 v4 的挂载方式收集 FX 来源：
//        Descriptor 的 FX 槽 + Avatar 上 layerType == FX 的 Modular Avatar Merge Animator。
//      Gesture / Action 等非 FX 的 Merge Animator 不会被当成形态键来源。
//
//    · ShapeKeyExpressionsTool.Sync(descriptor, groups, outputFolder)
//      生成 / 合并 VRCExpressionParameters 与 VRCExpressionsMenu（直写 Descriptor，与 v4 一致）：
//          - 不创建 ModularAvatarParameters / ModularAvatarMenuInstaller 组件
//          - Parameters：空则新建并挂上；已有则保留全部原有参数、只追加缺失的 Int 参数
//          - Menu：空则新建并挂上；已有则保留原有控件（如 GoGoLoco），并按用户的平铺习惯
//            直接写根菜单：每组参数先放「参数名 = 0」关闭项，再按数值升序放各形态键 Toggle，
//            不额外套「形态键」分组子菜单；超过 8 格时用「下一页」续页。
//            根菜单已被原有 8 个控件占满时，才套一层总菜单「原有菜单 + 形态键」。
//        返回 ExprSyncResult（含弹窗文案、警告、生成的资产引用）。
//
//    · ShapeKeyExpressionsTool.SyncFromAvatar(descriptor, outputFolder)
//      一步到位：自动扫描 Avatar 的全部 FX 来源并生成 / 同步菜单与参数。
//
//    · ShapeKeyExpressionsTool.FindCandidateControllers(descriptor)
//        / FindFxControllerSources(descriptor)
//      自动查找 Avatar 上可作为形态键来源的 FX Controller：
//        Descriptor 的 FX 槽 → 各层物体上 layerType == FX 的 MA Merge Animator。
//      普通 Animator 组件不会被自动采信（v4 不用它挂控制器；需要时可手动指定）。
// ============================================================================

using UnityEngine;
using UnityEditor;
using UnityEditor.Animations;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace VrcExpressionMenuGenerator
{
    [Serializable]
    public class MenuParamValueSpec
    {
        public int value;
        public string label;
    }

    [Serializable]
    public class MenuParamGroupSpec
    {
        public string paramName;
        public List<MenuParamValueSpec> values = new List<MenuParamValueSpec>();
    }

    [Serializable]
    public class FxControllerSource
    {
        public AnimatorController controller;
        public string source = "";     // "Descriptor FX 槽" 或 "MA Merge Animator"
        public string location = "";   // 组件所在物体层级路径（FX 槽时为空）
    }

    // 输出文件夹里已有同类资产时的处理策略（与警告弹窗里的下拉菜单一一对应）
    public enum ExprConflictAction
    {
        Merge,    // 融合：保留已有资产内容，把新参数 / 形态键菜单合并进去
        Delete,   // 删除：直接删除输出文件夹里已有的菜单 / 参数资产（不备份），再重新生成
        Rename    // 重命名：不改旧资产，给本次生成的菜单 / 参数自动加编号后缀并挂到 Descriptor
    }

    // 输出文件夹内已有的同类资产 + Descriptor 当前引用的外部同类资产（仅用于警告窗展示）
    public class ExistingExprAssets
    {
        public readonly List<string> menuPaths = new List<string>();
        public readonly List<string> parameterPaths = new List<string>();
        public readonly List<string> externalMenuPaths = new List<string>();
        public readonly List<string> externalParameterPaths = new List<string>();

        public bool HasInFolder
        {
            get { return menuPaths.Count > 0 || parameterPaths.Count > 0; }
        }

        public bool HasExternal
        {
            get { return externalMenuPaths.Count > 0 || externalParameterPaths.Count > 0; }
        }

        public bool HasAny
        {
            get { return HasInFolder || HasExternal; }
        }
    }

    public class ExprSyncResult
    {
        public bool success = true;
        public string error = "";
        public string paramsMessage = "";
        public string menuMessage = "";
        public int menuAssetsCreated;
        public VRCExpressionsMenu menuAsset;
        public string mainMenuMessage = "";
        public readonly List<string> notes = new List<string>();
        public readonly List<string> warnings = new List<string>();

        public string ToDialogText()
        {
            var sb = new StringBuilder();
            if (!success && !string.IsNullOrEmpty(error)) sb.AppendLine("原因：" + error);
            if (!string.IsNullOrEmpty(paramsMessage)) sb.AppendLine("【参数】" + paramsMessage);
            if (!string.IsNullOrEmpty(menuMessage)) sb.AppendLine("【菜单】" + menuMessage);
            if (!string.IsNullOrEmpty(mainMenuMessage))
            {
                sb.AppendLine();
                sb.AppendLine("★ 主菜单（挂载目标）★");
                sb.AppendLine(mainMenuMessage);
            }
            if (notes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("说明：");
                for (int i = 0; i < notes.Count; i++) sb.AppendLine("· " + notes[i]);
            }
            if (warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("提示 / 警告：");
                for (int i = 0; i < warnings.Count; i++) sb.AppendLine("· " + warnings[i]);
            }
            return sb.ToString().TrimEnd();
        }

        public string ToLogText()
        {
            var sb = new StringBuilder();
            sb.Append(success ? "成功" : ("失败：" + error));
            if (!string.IsNullOrEmpty(paramsMessage)) sb.Append(" | 参数：" + paramsMessage);
            if (!string.IsNullOrEmpty(menuMessage)) sb.Append(" | 菜单：" + menuMessage);
            if (!string.IsNullOrEmpty(mainMenuMessage)) sb.Append(" | 主菜单：" + mainMenuMessage.Replace("\n", "；"));
            for (int i = 0; i < notes.Count; i++) sb.Append(" | 说明：" + notes[i]);
            for (int i = 0; i < warnings.Count; i++) sb.Append(" | 警告：" + warnings[i]);
            return sb.ToString();
        }
    }

    public static class ShapeKeyExpressionsTool
    {
        public const string PluginId = "vrc-expression-menu-generator";
        public const string DisplayName = "VRChat 表达式菜单与参数生成器";

        private const string EntryName = "形态键";
        private const string MenuPrefix = "ShapeKeyMenu_";
        private const string GeneratedRootMenuPrefix = "ShapeKeyExpressionsMenu_";
        private const string GeneratedParamsFile = "ShapeKeyExpressionParameters.asset";
        private const int MaxControls = 8;          // VRCExpressionsMenu.MAX_CONTROLS
        private const int MaxLabelLength = 48;

        // ════════════════════════════════════════════════════════════════════
        //  公开 API：扫描 Controller
        // ════════════════════════════════════════════════════════════════════

        public static List<MenuParamGroupSpec> ScanController(AnimatorController controller)
        {
            if (controller == null) return new List<MenuParamGroupSpec>();

            var groups = new List<MenuParamGroupSpec>();
            var map = new Dictionary<string, MenuParamGroupSpec>();
            ScanControllerInto(controller, groups, map);
            SortAllGroupValues(groups);
            return groups;
        }

        public static List<MenuParamGroupSpec> ScanControllers(IEnumerable<AnimatorController> controllers)
        {
            var groups = new List<MenuParamGroupSpec>();
            if (controllers == null) return groups;

            var map = new Dictionary<string, MenuParamGroupSpec>();
            foreach (var controller in controllers)
            {
                if (controller == null) continue;
                ScanControllerInto(controller, groups, map);
            }
            SortAllGroupValues(groups);
            return groups;
        }

        // 诊断用：列出 FX 来源里没有被识别为形态键开关层的 Layer（Controller名 / Layer名）。
        public static List<string> ScanUnrecognizedLayers(IEnumerable<AnimatorController> controllers)
        {
            var result = new List<string>();
            if (controllers == null) return result;

            foreach (var controller in controllers)
            {
                if (controller == null) continue;
                var intParams = new HashSet<string>();
                var controllerParams = controller.parameters;
                if (controllerParams != null)
                {
                    for (int i = 0; i < controllerParams.Length; i++)
                    {
                        var p = controllerParams[i];
                        if (p != null && p.type == AnimatorControllerParameterType.Int && !string.IsNullOrEmpty(p.name))
                            intParams.Add(p.name);
                    }
                }

                var layers = controller.layers;
                if (layers == null) continue;
                for (int li = 0; li < layers.Length; li++)
                {
                    var layer = layers[li];
                    if (layer == null || layer.stateMachine == null) continue;

                    string paramName;
                    int paramValue;
                    if (TryExtractToggle(layer, intParams, out paramName, out paramValue)) continue;

                    string layerName = string.IsNullOrEmpty(layer.name) ? "(未命名层)" : layer.name;
                    result.Add(controller.name + " / " + layerName);
                }
            }
            return result;
        }

        // 按 v4 的挂载方式收集 Avatar 的 FX 来源并聚合扫描：
        //   FX 槽 + 所有 layerType == FX 的 MA Merge Animator。
        public static List<MenuParamGroupSpec> ScanAvatar(VRCAvatarDescriptor descriptor,
            out List<FxControllerSource> sources)
        {
            sources = FindFxControllerSources(descriptor);
            var controllers = new List<AnimatorController>(sources.Count);
            for (int i = 0; i < sources.Count; i++)
            {
                if (sources[i] != null && sources[i].controller != null)
                    controllers.Add(sources[i].controller);
            }
            return ScanControllers(controllers);
        }

        private static void ScanControllerInto(AnimatorController controller,
            List<MenuParamGroupSpec> groups, Dictionary<string, MenuParamGroupSpec> map)
        {
            if (controller == null) return;

            var intParams = new HashSet<string>();
            var controllerParams = controller.parameters;
            if (controllerParams != null)
            {
                for (int i = 0; i < controllerParams.Length; i++)
                {
                    var p = controllerParams[i];
                    if (p != null && p.type == AnimatorControllerParameterType.Int && !string.IsNullOrEmpty(p.name))
                        intParams.Add(p.name);
                }
            }
            if (intParams.Count == 0) return;

            var layers = controller.layers;
            if (layers == null) return;

            for (int li = 0; li < layers.Length; li++)
            {
                var layer = layers[li];
                if (layer == null || layer.stateMachine == null) continue;

                string paramName;
                int paramValue;
                if (!TryExtractToggle(layer, intParams, out paramName, out paramValue)) continue;

                string label = layer.name;
                if (string.IsNullOrEmpty(label)) label = paramName + " = " + paramValue;

                MenuParamGroupSpec group;
                if (!map.TryGetValue(paramName, out group))
                {
                    group = new MenuParamGroupSpec { paramName = paramName };
                    map[paramName] = group;
                    groups.Add(group);
                }

                AddGroupOption(group, paramValue, label);
            }
        }

        private static void AddGroupOption(MenuParamGroupSpec group, int value, string label)
        {
            MenuParamValueSpec existing = null;
            for (int v = 0; v < group.values.Count; v++)
            {
                if (group.values[v].value == value) { existing = group.values[v]; break; }
            }

            if (existing == null)
            {
                group.values.Add(new MenuParamValueSpec { value = value, label = label });
            }
            else if (!string.IsNullOrEmpty(label) && !LabelAlreadyContains(existing.label, label))
            {
                existing.label = string.IsNullOrEmpty(existing.label) ? label : existing.label + " + " + label;
            }
        }

        private static bool LabelAlreadyContains(string combined, string label)
        {
            if (string.IsNullOrEmpty(combined)) return false;
            if (combined == label) return true;
            var parts = combined.Split(new[] { " + " }, StringSplitOptions.None);
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == label) return true;
            }
            return false;
        }

        private static void SortAllGroupValues(List<MenuParamGroupSpec> groups)
        {
            for (int i = 0; i < groups.Count; i++)
                groups[i].values.Sort((a, b) => a.value.CompareTo(b.value));
        }

        // 严格识别本系列动画生成器生成的形态键开关层：
        //   Layer 内同时有 Off / On 两个状态；Off 是默认状态；
        //   Off → On 的条件是 Int 参数 Equals(数值 > 0)；
        //   On → Off 的条件是同一个 Int 参数 NotEqual(同一数值)。
        // 这样不会把 GoGoLoco 等其它 FX 层误当成形态键开关。
        private static bool TryExtractToggle(AnimatorControllerLayer layer, HashSet<string> intParams,
            out string paramName, out int paramValue)
        {
            paramName = null;
            paramValue = 0;

            var sm = layer.stateMachine;
            if (sm == null) return false;

            AnimatorState off = null;
            AnimatorState on = null;
            var states = sm.states;
            if (states == null) return false;
            for (int i = 0; i < states.Length; i++)
            {
                var st = states[i].state;
                if (st == null) continue;
                if (st.name == "Off") off = st;
                else if (st.name == "On") on = st;
            }
            if (off == null || on == null) return false;

            bool foundEquals = false;
            string foundName = null;
            int foundValue = 0;

            var offTransitions = off.transitions;
            if (offTransitions != null)
            {
                for (int ti = 0; ti < offTransitions.Length; ti++)
                {
                    var t = offTransitions[ti];
                    if (t == null || t.destinationState != on) continue;
                    var conds = t.conditions;
                    if (conds == null) continue;
                    for (int ci = 0; ci < conds.Length; ci++)
                    {
                        var c = conds[ci];
                        if (c.mode == AnimatorConditionMode.Equals &&
                            !string.IsNullOrEmpty(c.parameter) &&
                            intParams.Contains(c.parameter) &&
                            c.threshold >= 1f)
                        {
                            foundEquals = true;
                            foundName = c.parameter;
                            foundValue = Mathf.RoundToInt(c.threshold);
                            break;
                        }
                    }
                    if (foundEquals) break;
                }
            }
            if (!foundEquals) return false;

            bool foundNotEqual = false;
            var onTransitions = on.transitions;
            if (onTransitions != null)
            {
                for (int ti = 0; ti < onTransitions.Length; ti++)
                {
                    var t = onTransitions[ti];
                    if (t == null || t.destinationState != off) continue;
                    var conds = t.conditions;
                    if (conds == null) continue;
                    for (int ci = 0; ci < conds.Length; ci++)
                    {
                        var c = conds[ci];
                        if (c.mode == AnimatorConditionMode.NotEqual &&
                            c.parameter == foundName &&
                            Mathf.RoundToInt(c.threshold) == foundValue)
                        {
                            foundNotEqual = true;
                            break;
                        }
                    }
                    if (foundNotEqual) break;
                }
            }
            if (!foundNotEqual) return false;

            paramName = foundName;
            paramValue = foundValue;
            return true;
        }

        // ════════════════════════════════════════════════════════════════════
        //  公开 API：自动查找 Controller
        // ════════════════════════════════════════════════════════════════════

        public static List<AnimatorController> FindCandidateControllers(VRCAvatarDescriptor descriptor)
        {
            var sources = FindFxControllerSources(descriptor);
            var result = new List<AnimatorController>(sources.Count);
            for (int i = 0; i < sources.Count; i++)
            {
                if (sources[i] != null && sources[i].controller != null)
                    result.Add(sources[i].controller);
            }
            return result;
        }

        // 只收集 v4 会用到的 FX 来源：
        //   1) Descriptor 的 FX 槽；
        //   2) Avatar 层级里 layerType == FX 的 Modular Avatar Merge Animator。
        // 不采信 Gesture / Action 等其它层的 Merge Animator，也不自动采信普通 Animator 组件。
        public static List<FxControllerSource> FindFxControllerSources(VRCAvatarDescriptor descriptor)
        {
            var sources = new List<FxControllerSource>();
            if (descriptor == null) return sources;

            var seen = new HashSet<AnimatorController>();

            // 1) Descriptor 的 FX 槽
            try
            {
                var layers = descriptor.baseAnimationLayers;
                if (layers != null)
                {
                    for (int i = 0; i < layers.Length; i++)
                    {
                        if (layers[i].type != VRCAvatarDescriptor.AnimLayerType.FX) continue;
                        var ac = layers[i].animatorController as AnimatorController;
                        if (ac != null && seen.Add(ac))
                        {
                            sources.Add(new FxControllerSource
                            {
                                controller = ac,
                                source = "Descriptor FX 槽",
                                location = ""
                            });
                        }
                    }
                }
            }
            catch { /* 旧版 SDK 结构差异时忽略 */ }

            // 2) layerType == FX 的 Modular Avatar Merge Animator（反射，不硬依赖 MA 程序集）
            try
            {
                var comps = descriptor.GetComponentsInChildren<Component>(true);
                for (int i = 0; i < comps.Length; i++)
                {
                    var comp = comps[i];
                    if (comp == null) continue;
                    var type = comp.GetType();
                    string fullName = type.FullName ?? type.Name;
                    if (fullName.IndexOf("MergeAnimator", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (!IsMergeAnimatorTargetFx(comp, type)) continue;

                    var field = type.GetField("animator",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (field == null) continue;
                    var ac = field.GetValue(comp) as AnimatorController;
                    if (ac == null) continue; // 空 animator 的 MA 组件跳过（构建会报 MA-1300）
                    if (!seen.Add(ac)) continue;

                    sources.Add(new FxControllerSource
                    {
                        controller = ac,
                        source = "MA Merge Animator",
                        location = GetHierarchyPath(descriptor.transform, comp.transform)
                    });
                }
            }
            catch { }

            return sources;
        }

        private static bool IsMergeAnimatorTargetFx(Component comp, Type type)
        {
            var layerField = type.GetField("layerType",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (layerField == null) return true; // 字段缺失的版本按 MA 默认（FX）处理

            object raw;
            try { raw = layerField.GetValue(comp); }
            catch { return false; }
            if (raw == null) return true;

            try
            {
                return Convert.ToInt32(raw) == (int)VRCAvatarDescriptor.AnimLayerType.FX;
            }
            catch
            {
                return string.Equals(raw.ToString(), "FX", StringComparison.OrdinalIgnoreCase);
            }
        }

        private static string GetHierarchyPath(Transform root, Transform target)
        {
            if (target == null) return "";
            var parts = new List<string>();
            var t = target;
            while (t != null)
            {
                parts.Add(t.name);
                if (root != null && t == root) break;
                t = t.parent;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        // ════════════════════════════════════════════════════════════════════
        //  公开 API：扫描输出文件夹里已有的同类资产（菜单 / 参数）
        // ════════════════════════════════════════════════════════════════════

        public static ExistingExprAssets FindExistingExprAssets(string outputFolder)
        {
            var result = new ExistingExprAssets();
            outputFolder = NormalizeFolder(outputFolder);
            if (!IsValidAssetsFolder(outputFolder)) return result;
            if (!AssetDatabase.IsValidFolder(outputFolder)) return result;

            try
            {
                foreach (string guid in AssetDatabase.FindAssets("t:ScriptableObject", new[] { outputFolder }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(path) || AssetDatabase.IsValidFolder(path)) continue;

                    var obj = AssetDatabase.LoadMainAssetAtPath(path);
                    if (obj is VRCExpressionsMenu)
                    {
                        if (!result.menuPaths.Contains(path)) result.menuPaths.Add(path);
                    }
                    else if (obj is VRCExpressionParameters)
                    {
                        if (!result.parameterPaths.Contains(path)) result.parameterPaths.Add(path);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[菜单与参数同步] 扫描输出文件夹已有资产失败：" + ex.Message);
            }

            result.menuPaths.Sort(StringComparer.Ordinal);
            result.parameterPaths.Sort(StringComparer.Ordinal);
            return result;
        }

        // 警告窗使用：输出文件夹内的同类资产 + Descriptor 当前引用的文件夹外同类资产。
        // 注意：「删除」策略仍然只删输出文件夹内的资产，绝不删 Descriptor 引用的外部资产。
        public static ExistingExprAssets FindConflictExprAssets(string outputFolder, VRCAvatarDescriptor descriptor)
        {
            var result = FindExistingExprAssets(outputFolder);
            outputFolder = NormalizeFolder(outputFolder);

            if (descriptor != null)
            {
                if (descriptor.expressionsMenu != null)
                {
                    string p = NormalizeAssetPath(AssetDatabase.GetAssetPath(descriptor.expressionsMenu));
                    if (!string.IsNullOrEmpty(p) && result.menuPaths.IndexOf(p) < 0 && result.externalMenuPaths.IndexOf(p) < 0)
                        result.externalMenuPaths.Add(p);
                }
                if (descriptor.expressionParameters != null)
                {
                    string p = NormalizeAssetPath(AssetDatabase.GetAssetPath(descriptor.expressionParameters));
                    if (!string.IsNullOrEmpty(p) && result.parameterPaths.IndexOf(p) < 0 && result.externalParameterPaths.IndexOf(p) < 0)
                        result.externalParameterPaths.Add(p);
                }
            }

            result.externalMenuPaths.Sort(StringComparer.Ordinal);
            result.externalParameterPaths.Sort(StringComparer.Ordinal);
            return result;
        }

        private static string NormalizeAssetPath(string path)
        {
            return string.IsNullOrEmpty(path) ? "" : path.Replace("\\", "/");
        }

        // ════════════════════════════════════════════════════════════════════
        //  公开 API：生成 / 合并 VRCExpressionParameters + VRCExpressionsMenu
        // ════════════════════════════════════════════════════════════════════

        public static ExprSyncResult Sync(VRCAvatarDescriptor descriptor,
            List<MenuParamGroupSpec> groups, string outputFolder)
        {
            return Sync(descriptor, groups, outputFolder, ExprConflictAction.Merge);
        }

        public static ExprSyncResult Sync(VRCAvatarDescriptor descriptor,
            List<MenuParamGroupSpec> groups, string outputFolder, ExprConflictAction conflictAction)
        {
            var r = new ExprSyncResult();
            if (descriptor == null)
            {
                r.success = false;
                r.error = "VRCAvatarDescriptor 为空。";
                return r;
            }

            outputFolder = NormalizeFolder(outputFolder);
            if (!IsValidAssetsFolder(outputFolder))
            {
                r.success = false;
                r.error = "输出文件夹必须是 Assets 内的路径。";
                return r;
            }

            if (groups == null) groups = new List<MenuParamGroupSpec>();

            // 预检：没有有效形态键组时直接报错返回，不建文件夹、不动 Descriptor、不建空资产。
            var candidateGroups = new List<MenuParamGroupSpec>();
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (g == null || string.IsNullOrEmpty(g.paramName) || g.values == null || g.values.Count == 0) continue;
                candidateGroups.Add(g);
            }
            if (candidateGroups.Count == 0)
            {
                r.success = false;
                r.error = "没有识别到可写入菜单的形态键参数组（需要至少 1 个带数值的形态键开关层）。未修改任何资产。";
                return r;
            }

            bool descriptorChanged = false;
            string ownerTag = OwnerPageTag(descriptor);
            try
            {
                // ══════════════════════════════════════════════════════════════
                //  0. 先做纯内存规划：决定哪些组可注册 / 被跳过，以及每个新 Int 参数所需位宽。
                //     规划完成前不写任何资产、不改 Descriptor；若最终 0 组可用则直接失败返回。
                // ══════════════════════════════════════════════════════════════
                bool descriptorParamsExternal = IsAssetOutsideFolder(descriptor.expressionParameters, outputFolder);
                bool descriptorMenuExternal = IsAssetOutsideFolder(descriptor.expressionsMenu, outputFolder);

                // 「融合」沿用 Descriptor 现有参数表；「删除」若 Descriptor 指向文件夹外参数表也沿用它（只清输出文件夹，不动外部内容）；
                // 其余情况（重命名、删除且原参数表为空/在输出文件夹内）按空表重新规划。
                VRCExpressionParameters planParamsAsset =
                    (conflictAction == ExprConflictAction.Merge ||
                     (conflictAction == ExprConflictAction.Delete && descriptorParamsExternal))
                        ? descriptor.expressionParameters
                        : null;

                var paramList = new List<VRCExpressionParameters.Parameter>();
                var paramByName = new Dictionary<string, VRCExpressionParameters.Parameter>();
                bool paramListChanged = planParamsAsset == null || planParamsAsset.parameters == null;

                if (planParamsAsset != null && planParamsAsset.parameters != null)
                {
                    for (int i = 0; i < planParamsAsset.parameters.Length; i++)
                    {
                        var p = planParamsAsset.parameters[i];
                        if (p == null) { paramListChanged = true; continue; }
                        paramList.Add(p);
                        if (!string.IsNullOrEmpty(p.name) && !paramByName.ContainsKey(p.name))
                            paramByName[p.name] = p;
                    }
                }

                int usedCost = planParamsAsset != null ? SafeCalcTotalCost(planParamsAsset, paramList) : 0;
                int maxCost = VRCExpressionParameters.MAX_PARAMETER_COST;
                int maxCount = VRCExpressionParameters.MAX_PARAMETER_COUNT;

                var addedParams = new List<string>();
                var existingParams = new List<string>();
                var skippedGroups = new HashSet<string>();

                for (int gi = 0; gi < candidateGroups.Count; gi++)
                {
                    var g = candidateGroups[gi];
                    string name = g.paramName;

                    VRCExpressionParameters.Parameter existing;
                    if (paramByName.TryGetValue(name, out existing))
                    {
                        if (existing.valueType != VRCExpressionParameters.ValueType.Int)
                        {
                            skippedGroups.Add(name);
                            r.warnings.Add(
                                $"参数「{name}」在参数表里已存在但不是 Int 类型（{existing.valueType}），" +
                                "无法用于本工具的 Int 开关：已跳过它的参数写入和菜单生成。");
                            continue;
                        }
                        if (!existingParams.Contains(name)) existingParams.Add(name);
                        if (!existing.networkSynced)
                            r.warnings.Add($"参数「{name}」已存在但 networkSynced=false（保留原设置；菜单本地可用，他人可能看不到同步效果）。");

                        int oldBits = TryGetIntBitWidth(existing);
                        int maxVal = GetGroupMaxValue(g);
                        int maxSupported = oldBits >= 8 ? 255 : ((1 << oldBits) - 1);
                        if (maxVal > maxSupported)
                            r.warnings.Add(
                                $"参数「{name}」已存在但位宽为 {oldBits} 位（最多表示 {maxSupported}），" +
                                $"本次扫描到的值最大为 {maxVal}，运行时会被截断。请先在 VRChat SDK 面板里把该参数位宽调大。");
                        continue;
                    }

                    int needBits = HasIntBitWidthField() ? ComputeIntBitWidthForGroup(g) : 8;
                    int maxScanValue = GetGroupMaxValue(g);
                    if (!HasIntBitWidthField())
                        r.notes.Add("当前 VRChat SDK 的 Int 参数不支持 bitWidth 字段，新增参数统一按 8 位预算。");
                    if (maxScanValue > 255)
                        r.warnings.Add($"参数「{name}」扫描到的值最大为 {maxScanValue}，超过 VRChat Int 参数上限 255，运行时会被截断。");
                    if (paramList.Count >= maxCount || usedCost + needBits > maxCost)
                    {
                        skippedGroups.Add(name);
                        r.warnings.Add(
                            $"参数「{name}」未注册：VRCExpressionParameters 已达上限" +
                            $"（{usedCost}/{maxCost} 位，{paramList.Count}/{maxCount} 个；本参数需要 {needBits} 位）。请先精简现有参数后重新同步。");
                        continue;
                    }

                    var np = new VRCExpressionParameters.Parameter
                    {
                        name = name,
                        valueType = VRCExpressionParameters.ValueType.Int,
                        saved = true,
                        defaultValue = 0f,
                        networkSynced = true
                    };
                    TrySetBitWidth(np, (byte)needBits);
                    paramList.Add(np);
                    paramByName[name] = np;
                    usedCost += needBits;
                    addedParams.Add(name);
                    paramListChanged = true;
                }

                // 最终可写入菜单的组（过滤掉全部被跳过的组）
                var eligible = new List<MenuParamGroupSpec>();
                for (int i = 0; i < candidateGroups.Count; i++)
                {
                    var g = candidateGroups[i];
                    if (skippedGroups.Contains(g.paramName)) continue;
                    if (!paramByName.ContainsKey(g.paramName)) continue;
                    eligible.Add(g);
                }
                if (eligible.Count == 0)
                {
                    r.success = false;
                    r.error = "没有可写入菜单的 Int 参数组：所有识别到的参数组都被跳过（原因见下方警告）。未修改任何资产。";
                    return r;
                }

                EnsureFolder(outputFolder);
                Undo.RecordObject(descriptor, "同步 VRChat 菜单与参数");

                // ── 冲突策略：删除 = 直接删掉输出文件夹里已有的菜单 / 参数资产（不备份）──
                //    只删输出文件夹里的资产；Descriptor 引用的文件夹外资产不会被删除。
                if (conflictAction == ExprConflictAction.Delete)
                {
                    var existingAssets = FindExistingExprAssets(outputFolder);
                    var toDelete = new List<string>();
                    toDelete.AddRange(existingAssets.menuPaths);
                    toDelete.AddRange(existingAssets.parameterPaths);
                    var deleteSet = new HashSet<string>(toDelete);

                    if (descriptor.expressionParameters != null)
                    {
                        string curParamsPath = NormalizeAssetPath(AssetDatabase.GetAssetPath(descriptor.expressionParameters));
                        if (!string.IsNullOrEmpty(curParamsPath) && deleteSet.Contains(curParamsPath))
                        {
                            descriptor.expressionParameters = null;
                            descriptorChanged = true;
                        }
                    }
                    if (descriptor.expressionsMenu != null)
                    {
                        string curMenuPath = NormalizeAssetPath(AssetDatabase.GetAssetPath(descriptor.expressionsMenu));
                        if (!string.IsNullOrEmpty(curMenuPath) && deleteSet.Contains(curMenuPath))
                        {
                            descriptor.expressionsMenu = null;
                            descriptorChanged = true;
                        }
                    }

                    var deletedPaths = new List<string>();
                    for (int i = 0; i < toDelete.Count; i++)
                    {
                        string path = toDelete[i];
                        if (string.IsNullOrEmpty(path)) continue;
                        if (AssetDatabase.DeleteAsset(path)) deletedPaths.Add(path);
                        else r.warnings.Add("删除旧资产失败（已跳过）：" + path);
                    }

                    if (deletedPaths.Count > 0)
                    {
                        r.notes.Add("已按「删除」方案直接删除输出文件夹里已有的同类资产（不备份）：" +
                                    string.Join("、", deletedPaths.ToArray()));
                        descriptorChanged = true;
                    }
                }

                // 「删除」仅当 Descriptor 原有参数表为空 / 在输出文件夹内删除后才新建；
                // 若原参数表位于输出文件夹之外则继续沿用（等价合并），不切断 Avatar 原有参数。
                bool forceNewParams = conflictAction == ExprConflictAction.Rename ||
                                      (conflictAction == ExprConflictAction.Delete && !descriptorParamsExternal);

                // ══════════════════════════════════════════════════════════════
                //  1. VRCExpressionParameters：创建 / 加载后，把已规划好的参数列表写入
                // ══════════════════════════════════════════════════════════════
                VRCExpressionParameters expParams = forceNewParams ? null : descriptor.expressionParameters;
                bool paramsAssetJustCreated = false;

                if (expParams == null)
                {
                    string paramsPath = outputFolder + "/" + GeneratedParamsFile;
                    if (forceNewParams)
                    {
                        paramsPath = MakeUniqueAssetPath(outputFolder, GeneratedParamsFile);
                        expParams = ScriptableObject.CreateInstance<VRCExpressionParameters>();
                        expParams.parameters = new VRCExpressionParameters.Parameter[0];
                        expParams.isEmpty = false;
                        AssetDatabase.CreateAsset(expParams, paramsPath);
                        paramsAssetJustCreated = true;
                        if (conflictAction == ExprConflictAction.Rename)
                            r.notes.Add("已按「重命名」方案新建 VRCExpressionParameters：" + paramsPath + "（并挂到 Descriptor；旧参数表不改）");
                        else
                            r.notes.Add("已按「删除」方案新建 VRCExpressionParameters：" + paramsPath + "（并挂到 Descriptor；文件夹外旧资产不改）");
                    }
                    else
                    {
                        expParams = AssetDatabase.LoadAssetAtPath<VRCExpressionParameters>(paramsPath);
                        if (expParams == null)
                        {
                            if (AssetDatabase.LoadMainAssetAtPath(paramsPath) != null)
                                paramsPath = AssetDatabase.GenerateUniqueAssetPath(paramsPath);
                            expParams = ScriptableObject.CreateInstance<VRCExpressionParameters>();
                            expParams.parameters = new VRCExpressionParameters.Parameter[0];
                            expParams.isEmpty = false;
                            AssetDatabase.CreateAsset(expParams, paramsPath);
                            paramsAssetJustCreated = true;
                            r.notes.Add("已新建 VRCExpressionParameters：" + paramsPath + "（并挂到 Descriptor）");
                        }
                        else
                        {
                            r.notes.Add("已把现有 VRCExpressionParameters 挂到 Descriptor：" + paramsPath);
                        }
                    }
                    descriptor.expressionParameters = expParams;
                    descriptorChanged = true;
                }
                else if (string.IsNullOrEmpty(AssetDatabase.GetAssetPath(expParams)))
                {
                    r.warnings.Add("Descriptor 上的 Expression Parameters 不是工程内的资产文件，无法保存修改；请先把它保存成 .asset。");
                }

                if (paramListChanged || paramsAssetJustCreated)
                {
                    if (!paramsAssetJustCreated && !string.IsNullOrEmpty(AssetDatabase.GetAssetPath(expParams)))
                        Undo.RecordObject(expParams, "同步 VRChat 参数");
                    expParams.parameters = paramList.ToArray();
                    expParams.isEmpty = false;
                    EditorUtility.SetDirty(expParams);

                    // 关键：新建参数表后、创建根菜单之前立刻落盘。
                    // 「删除」方案会在同一帧里“删旧资产 → 同路径新建参数表 → 再新建根菜单”，
                    // 后续 CreateAsset 可能触发资源导入，把尚未落盘的新参数表按磁盘上的空表重载，
                    // 导致最终 parameters: []（菜单控件正常但参数表为空）。
                    if (paramsAssetJustCreated && !string.IsNullOrEmpty(AssetDatabase.GetAssetPath(expParams)))
                        AssetDatabase.SaveAssets();
                }

                if (addedParams.Count > 0)
                {
                    r.paramsMessage = $"已注册 {addedParams.Count} 个 Int 参数（{JoinNames(addedParams)}）" +
                                      (existingParams.Count > 0 ? $"；已存在 {existingParams.Count} 个（{JoinNames(existingParams)}）" : "") + "。";
                }
                else if (existingParams.Count > 0)
                {
                    r.paramsMessage = $"{existingParams.Count} 个 Int 参数均已在参数表里（{JoinNames(existingParams)}），无需新增。";
                }
                else
                {
                    r.paramsMessage = "没有新增参数。";
                }

                // ══════════════════════════════════════════════════════════════
                //  2. VRCExpressionsMenu：没有就新建，有就合并（保留根菜单其它控件）
                // ══════════════════════════════════════════════════════════════
                // 「删除」若 Descriptor 原菜单在输出文件夹之外，则继续沿用它并合并控件（只清文件夹内）；
                // 若原菜单为空或位于输出文件夹内（会被删除/置空），则新建；「重命名」始终新建唯一文件名并改挂。
                bool forceNewMenu = conflictAction == ExprConflictAction.Rename ||
                                    (conflictAction == ExprConflictAction.Delete && !descriptorMenuExternal);
                VRCExpressionsMenu rootMenu = forceNewMenu ? null : descriptor.expressionsMenu;
                bool rootMenuJustCreated = false;

                if (rootMenu == null)
                {
                    string defaultMenuFile = GeneratedRootMenuPrefix + SafeDescriptorName(descriptor) + ".asset";
                    if (forceNewMenu)
                    {
                        string menuPath = MakeUniqueAssetPath(outputFolder, defaultMenuFile);
                        rootMenu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
                        rootMenu.controls = new List<VRCExpressionsMenu.Control>();
                        rootMenu.Parameters = expParams;
                        AssetDatabase.CreateAsset(rootMenu, menuPath);
                        rootMenuJustCreated = true;
                        if (conflictAction == ExprConflictAction.Rename)
                            r.notes.Add("已按「重命名」方案新建 VRCExpressionsMenu：" + menuPath + "（并挂到 Descriptor；旧菜单不改）");
                        else
                            r.notes.Add("已按「删除」方案新建 VRCExpressionsMenu：" + menuPath + "（并挂到 Descriptor；文件夹外旧资产不改）");
                    }
                    else
                    {
                        string menuPath = outputFolder + "/" + defaultMenuFile;
                        rootMenu = AssetDatabase.LoadAssetAtPath<VRCExpressionsMenu>(menuPath);
                        if (rootMenu == null)
                        {
                            if (AssetDatabase.LoadMainAssetAtPath(menuPath) != null)
                                menuPath = AssetDatabase.GenerateUniqueAssetPath(menuPath);
                            rootMenu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
                            rootMenu.controls = new List<VRCExpressionsMenu.Control>();
                            rootMenu.Parameters = expParams;
                            AssetDatabase.CreateAsset(rootMenu, menuPath);
                            rootMenuJustCreated = true;
                            r.notes.Add("已新建 VRCExpressionsMenu：" + menuPath + "（并挂到 Descriptor）");
                        }
                        else
                        {
                            r.notes.Add("已把现有 VRCExpressionsMenu 挂到 Descriptor：" + menuPath);
                        }
                    }
                    descriptor.expressionsMenu = rootMenu;
                    descriptorChanged = true;
                }

                if (!rootMenuJustCreated)
                    Undo.RecordObject(rootMenu, "同步 VRChat 菜单");

                if (rootMenu.controls == null)
                {
                    rootMenu.controls = new List<VRCExpressionsMenu.Control>();
                    EditorUtility.SetDirty(rootMenu);
                }

                // 现有菜单的 Parameters 若指向另一份旧参数表，也统一改指本次 Descriptor 上的参数表，
                // 避免菜单 Inspector 里 Parameters 停留在旧表、与 Descriptor.expressionParameters 对不上。
                if (rootMenu.Parameters != expParams)
                {
                    string oldParamsName = rootMenu.Parameters != null ? rootMenu.Parameters.name : "空";
                    rootMenu.Parameters = expParams;
                    EditorUtility.SetDirty(rootMenu);
                    r.notes.Add($"已把根菜单「{rootMenu.name}」的 Parameters 从「{oldParamsName}」改为本次参数表「{expParams.name}」。");
                }

                if (!descriptor.customExpressions)
                {
                    descriptor.customExpressions = true;
                    descriptorChanged = true;
                    r.notes.Add("已开启 Descriptor 的 Custom Expressions（否则自定义菜单 / 参数不会生效）。");
                }

                if (descriptorChanged)
                    EditorUtility.SetDirty(descriptor);

                // eligible 已在规划阶段算好并保证 Count > 0
                r.menuAsset = rootMenu;

                // ── 按用户现有 VRCExpressionsMenu.asset 的平铺习惯生成 ──────────
                //   样例（furry 工程）：
                //     fase (fase=0), Angry (fase=1), Cry (fase=2),
                //     eye (eye=0), Eyes-Star (eye=1), Eyes-Love (eye=2), Eyes-Cry (eye=3),
                //     GoGoLoco (原有 SubMenu 保留)
                //   规则：
                //     · 每组参数先放 1 个「参数名 = 0」的 Toggle（关闭 / 复位项），
                //       再按数值升序放该组所有形态键 Toggle；不额外套「形态键」分组子菜单。
                //     · 保留根菜单里其它原有控件，新块插在第一个原有 SubMenu 之前
                //       （与样例里 GoGoLoco 排在形态键后面的习惯一致）。
                //     · 每页仍受 VRChat 8 格上限约束：超过时用「下一页」子菜单续页。
                //     · 根菜单已被 8 个原有控件占满时，仍保留旧版兜底：
                //       新建总菜单「原有菜单 + 形态键」。
                //     · 重同步时自动移除旧版「形态键」子菜单入口，以及引用受管参数的旧 Toggle，
                //       再按平铺结构重建（不会删除磁盘上的旧子菜单资产）。

                var managedParams = new HashSet<string>();
                for (int i = 0; i < eligible.Count; i++)
                    managedParams.Add(eligible[i].paramName);

                var flatControls = BuildFlatToggleControls(eligible);

                // 只移除能确认是本工具生成的旧控件：
                //   1) 名称确认为「形态键」/「下一页」且指向自有菜单（或空）的子菜单入口；
                //   2) 与本次将要生成的 Toggle 指纹完全一致（名称、参数名、数值、无图标、Style1、无子参数/标签）的旧 Toggle。
                // 用户手工添加的同参数控件（自定义文字、图标、样式等）会保留，不再一刀切删除。
                var preserved = new List<VRCExpressionsMenu.Control>();
                int removedLegacyEntry = 0;
                int removedOldToggles = 0;
                int unmatchedManagedControls = 0;
                if (rootMenu.controls != null)
                {
                    for (int i = 0; i < rootMenu.controls.Count; i++)
                    {
                        var c = rootMenu.controls[i];
                        if (c == null) continue;

                        if (IsOwnGeneratedSubMenuEntry(c))
                        {
                            removedLegacyEntry++;
                            continue;
                        }

                        if (IsOwnGeneratedToggle(c, flatControls))
                        {
                            removedOldToggles++;
                            continue;
                        }

                        // 受管参数上的控件但指纹未匹配：可能是已删除 / 改名的形态键旧项，也可能是用户自定义控件；
                        // 为免误删保留，但给出警告提醒可能有死项。
                        if (c.parameter != null && managedParams.Contains(c.parameter.name))
                            unmatchedManagedControls++;

                        preserved.Add(c);
                    }
                }
                if (unmatchedManagedControls > 0)
                {
                    r.warnings.Add(
                        $"根菜单里仍有 {unmatchedManagedControls} 个使用受管参数、但本次未匹配到生成指纹的控件（可能是已删除 / 改名的形态键旧项，或用户自定义控件）。已保留，请检查是否需要手动清理，避免旧值残留或占满根菜单。");
                }

                int insertIndex = preserved.FindIndex(c =>
                    c != null && c.type == VRCExpressionsMenu.Control.ControlType.SubMenu);
                if (insertIndex < 0) insertIndex = preserved.Count;

                bool autoWrapped = false;
                bool autoRootReused = false;
                string autoWrappedName = null;
                int extraPages = 0;
                int rootPlacedItems = flatControls.Count;
                int pagesTotal = 1;

                VRCExpressionsMenu existingOriginalMenu = IsAutoRootMenu(rootMenu) ? FindOriginalMenuInAutoRoot(rootMenu) : null;
                bool keepAutoRootStructure = existingOriginalMenu != null;

                if (preserved.Count >= MaxControls || keepAutoRootStructure)
                {
                    // 根菜单已经被 8 个原有控件占满：兜底套一层总菜单，形态键子菜单内部仍按平铺习惯。
                    // 如果当前根菜单本身已经是本工具生成的总菜单（AutoRoot），则保持稳定的两层结构：
                    // 继续沿用该总菜单资产，只更新「原有菜单」链接与「形态键」页，不再把总菜单摊平后反复套层。
                    // 「重命名」/「删除」时 wrapper、Main、AutoPageN 全部使用新文件名，不改写旧资产。
                    VRCExpressionsMenu wrapper;
                    if (keepAutoRootStructure)
                    {
                        wrapper = rootMenu;
                        autoRootReused = true;
                    }
                    else
                    {
                        string wrapperFile = GeneratedRootMenuPrefix + "AutoRoot_" + SafeDescriptorName(descriptor) + ".asset";
                        wrapper = GetOrCreateOwnMenu(outputFolder, wrapperFile, expParams, r, forceNewMenu);

                        // 防呆：如果待创建的 wrapper 恰好就是当前 rootMenu（同一个资产），
                        // 清空后把「原有菜单」指向自己会形成自引用并丢掉原控件；此时另建唯一文件名的新总菜单。
                        if (wrapper == rootMenu)
                        {
                            string uniqueWrapperFile = Path.GetFileName(MakeUniqueAssetPath(outputFolder, wrapperFile));
                            wrapper = GetOrCreateOwnMenu(outputFolder, uniqueWrapperFile, expParams, r, true);
                            r.notes.Add("检测到总菜单与当前根菜单是同一个资产，已改用唯一文件名新建总菜单以避免自引用。");
                        }
                    }

                    Undo.RecordObject(wrapper, "创建自动总菜单");
                    wrapper.Parameters = expParams;
                    if (wrapper.controls == null) wrapper.controls = new List<VRCExpressionsMenu.Control>();
                    else wrapper.controls.Clear();

                    var flatMenu = GetOrCreateOwnMenu(outputFolder, MainSubMenuFileName(ownerTag), expParams, r, forceNewMenu);
                    pagesTotal = FillFlatMenuPages(flatMenu, flatControls, outputFolder, 2, expParams, r, ownerTag, forceNewMenu);

                    VRCExpressionsMenu originalMenuAsset = keepAutoRootStructure ? existingOriginalMenu : rootMenu;
                    wrapper.controls.Add(MakeSubMenuControl("原有菜单", originalMenuAsset));

                    if (keepAutoRootStructure)
                    {
                        // 保留摊平期间可能留在 wrapper 上的其它非自有控件（最多给形态键入口留 1 格）。
                        int extrasAdded = 0;
                        int extraLimit = Mathf.Max(0, MaxControls - 2);
                        for (int i = 0; i < preserved.Count; i++)
                        {
                            var p = preserved[i];
                            if (p == null) continue;
                            if (p.type == VRCExpressionsMenu.Control.ControlType.SubMenu &&
                                p.name == "原有菜单") continue;
                            if (extrasAdded >= extraLimit)
                            {
                                r.warnings.Add("总菜单里超出 " + MaxControls + " 格上限的保留控件未写入，请精简根菜单后重新同步。");
                                break;
                            }
                            wrapper.controls.Add(p);
                            extrasAdded++;
                        }
                    }

                    var shapeEntry = MakeSubMenuControl(EntryName, flatMenu);
                    wrapper.controls.Add(shapeEntry);
                    EditorUtility.SetDirty(wrapper);

                    string oldRootName = originalMenuAsset != null ? originalMenuAsset.name : rootMenu.name;
                    descriptor.expressionsMenu = wrapper;
                    descriptorChanged = true;
                    EditorUtility.SetDirty(descriptor);
                    rootMenu = wrapper;
                    r.menuAsset = wrapper;
                    autoWrapped = true;
                    autoWrappedName = wrapper.name;
                    rootPlacedItems = 0;
                    extraPages = pagesTotal;
                    if (keepAutoRootStructure)
                    {
                        r.notes.Add(
                            $"已维持总菜单「{wrapper.name}」的两层结构（原有菜单 + {EntryName}）：" +
                            $"「原有菜单」继续指向「{oldRootName}」，「{EntryName}」平铺页已更新。");
                    }
                    else
                    {
                        r.notes.Add(
                            $"根菜单「{oldRootName}」已有 {MaxControls} 个控件（VRChat 上限），已自动套一层总菜单「{wrapper.name}」：" +
                            $"「原有菜单」→ 旧根菜单（原资产未改动），「{EntryName}」→ 平铺形态键页。");
                    }
                }
                else
                {
                    Undo.RecordObject(rootMenu, "同步 VRChat 菜单");
                    if (rootMenu.Parameters == null)
                        rootMenu.Parameters = expParams;

                    int freeSlots = MaxControls - preserved.Count;
                    if (flatControls.Count <= freeSlots)
                    {
                        // 全部直接平铺进根菜单
                        var finalControls = new List<VRCExpressionsMenu.Control>();
                        for (int i = 0; i < insertIndex; i++) finalControls.Add(preserved[i]);
                        finalControls.AddRange(flatControls);
                        for (int i = insertIndex; i < preserved.Count; i++) finalControls.Add(preserved[i]);
                        rootMenu.controls = finalControls;
                        EditorUtility.SetDirty(rootMenu);
                        pagesTotal = 1;
                    }
                    else
                    {
                        // 根菜单放得下多少放多少，最后一个位置留给「下一页」
                        int capacityOnRoot = freeSlots - 1; // preserved.Count <= 7，freeSlots >= 1，所以 >= 0
                        if (capacityOnRoot < 0) capacityOnRoot = 0;

                        var rootPortion = new List<VRCExpressionsMenu.Control>();
                        for (int i = 0; i < capacityOnRoot && i < flatControls.Count; i++)
                            rootPortion.Add(flatControls[i]);

                        var remaining = new List<VRCExpressionsMenu.Control>();
                        for (int i = capacityOnRoot; i < flatControls.Count; i++)
                            remaining.Add(flatControls[i]);

                        var firstNextPage = BuildFlatPageChain(remaining, outputFolder, 2, expParams, r, out extraPages, ownerTag, forceNewMenu);

                        var finalControls = new List<VRCExpressionsMenu.Control>();
                        for (int i = 0; i < insertIndex; i++) finalControls.Add(preserved[i]);
                        finalControls.AddRange(rootPortion);
                        for (int i = insertIndex; i < preserved.Count; i++) finalControls.Add(preserved[i]);
                        finalControls.Add(MakeSubMenuControl("下一页", firstNextPage));
                        rootMenu.controls = finalControls;
                        EditorUtility.SetDirty(rootMenu);

                        rootPlacedItems = rootPortion.Count;
                        pagesTotal = 1 + extraPages;
                    }
                }

                // 仅「融合」会清理输出文件夹里不再被新菜单树引用的自有旧续页；
                // 「删除」已在开头清完输出文件夹；「重命名」必须保证旧资产一个字节都不动。
                if (conflictAction == ExprConflictAction.Merge)
                    CleanupUnusedOwnPages(outputFolder, r.menuAsset, ownerTag, r);

                ValidateOwnedMenuTree(r.menuAsset, managedParams, expParams, r);

                if (removedLegacyEntry > 0 && !autoRootReused)
                {
                    r.notes.Add(conflictAction == ExprConflictAction.Merge
                        ? "已把旧的「形态键」/「下一页」自有子菜单入口从根菜单移除，并按平铺习惯重建（不再被引用的当前 Avatar 自有续页会清理）。"
                        : "已把旧的「形态键」/「下一页」自有子菜单入口从根菜单移除并重建（当前策略不额外清理旧续页）。");
                }
                if (removedOldToggles > 0)
                    r.notes.Add($"已按最新平铺结构重建 {removedOldToggles} 个本工具生成的旧形态键控件（指纹匹配的才重建，其它控件保留）。");

                // 成功写入后再记录外部资产的最终去向，避免中途异常时误报“已改挂”。
                if (conflictAction == ExprConflictAction.Delete)
                {
                    if (descriptorParamsExternal)
                        r.notes.Add("「删除」只清理输出文件夹内资产；Descriptor 原引用的文件夹外参数表继续沿用并合并本次参数：" +
                                    AssetDatabase.GetAssetPath(descriptor.expressionParameters));
                    if (descriptorMenuExternal)
                        r.notes.Add("「删除」只清理输出文件夹内资产；Descriptor 原引用的文件夹外菜单继续沿用并合并本次形态键控件：" +
                                    AssetDatabase.GetAssetPath(descriptor.expressionsMenu));
                }
                else if (conflictAction == ExprConflictAction.Rename)
                {
                    if (descriptorParamsExternal)
                        r.warnings.Add("「重命名」已把 Descriptor 改挂到新建参数表；原文件夹外参数表不再被 Avatar 引用（旧资产未修改）。");
                    if (descriptorMenuExternal)
                        r.warnings.Add("「重命名」已把 Descriptor 改挂到新建根菜单；原文件夹外菜单不再被 Avatar 引用（旧资产未修改）。");
                }

                string action = autoWrapped
                    ? (autoRootReused
                        ? $"已更新总菜单「{autoWrappedName}」（原有菜单 + {EntryName}）"
                        : $"根菜单已满 → 已新建总菜单「{autoWrappedName}」（原有菜单 + {EntryName}）并挂到 Descriptor")
                    : "已按你的平铺习惯同步根菜单形态键项（每组先放「参数名 = 0」关闭项）";

                if (autoWrapped)
                {
                    r.menuMessage = $"{action}：{eligible.Count} 组参数共 {flatControls.Count} 个控件，分 {pagesTotal} 页（每页最多 {MaxControls} 项）。";
                }
                else if (extraPages > 0)
                {
                    r.menuMessage = $"{action}：{eligible.Count} 组参数共 {flatControls.Count} 个控件（根菜单平铺 {rootPlacedItems} 项 + 「下一页」），共 {pagesTotal} 页（每页最多 {MaxControls} 项）。";
                }
                else
                {
                    r.menuMessage = $"{action}：{eligible.Count} 组参数共 {flatControls.Count} 个控件（含每组 1 个 0 值关闭项），全部平铺在根菜单，当前 {rootMenu.controls.Count}/{MaxControls} 格。";
                }

                // ── 特别标注「主菜单（挂载目标）」：融合套总菜单后会有两个分菜单（原有菜单 / 形态键），
                //    两个分菜单都挂在主菜单下面，用户需要认准并挂载的是主菜单，不是分菜单。──
                string mainMenuPath = AssetDatabase.GetAssetPath(r.menuAsset);
                r.mainMenuMessage = autoWrapped
                    ? "「" + r.menuAsset.name + "」\n路径：" + mainMenuPath +
                      "\n· 两个分菜单都挂在它下面：「原有菜单」→ 你原来的根菜单，「形态键」→ 平铺形态键页（续页也挂在它下面）；" +
                      "\n· 已自动写入 Avatar Descriptor 的 Expressions Menu 槽——Inspector 里请认准这张主菜单，挂载的是它，不是分菜单。"
                    : "「" + r.menuAsset.name + "」\n路径：" + mainMenuPath +
                      "\n· 形态键直接平铺在这张主菜单里，超出 8 格时由「下一页」续页串联（续页挂在它下面）；" +
                      "\n· 已自动写入 Avatar Descriptor 的 Expressions Menu 槽——Inspector 里请认准这张主菜单。";

                return r;
            }
            catch (Exception ex)
            {
                r.success = false;
                r.error = ex.Message;
                Debug.LogException(ex);
                return r;
            }
            finally
            {
                if (descriptorChanged)
                    EditorUtility.SetDirty(descriptor);
            }
        }

        public static ExprSyncResult SyncFromController(VRCAvatarDescriptor descriptor,
            AnimatorController controller, string outputFolder)
        {
            return Sync(descriptor, ScanController(controller), outputFolder);
        }

        public static ExprSyncResult SyncFromController(VRCAvatarDescriptor descriptor,
            AnimatorController controller, string outputFolder, ExprConflictAction conflictAction)
        {
            return Sync(descriptor, ScanController(controller), outputFolder, conflictAction);
        }

        // 一步到位：按 v4 的挂载方式扫描 Avatar 的全部 FX 来源（FX 槽 + FX 目标 MA Merge Animator），
        // 聚合分组后直写 Descriptor 的 ExpressionParameters / ExpressionsMenu。
        public static ExprSyncResult SyncFromAvatar(VRCAvatarDescriptor descriptor, string outputFolder)
        {
            return SyncFromAvatar(descriptor, outputFolder, ExprConflictAction.Merge);
        }

        public static ExprSyncResult SyncFromAvatar(VRCAvatarDescriptor descriptor, string outputFolder,
            ExprConflictAction conflictAction)
        {
            List<FxControllerSource> sources;
            var groups = ScanAvatar(descriptor, out sources);
            var result = Sync(descriptor, groups, outputFolder, conflictAction);
            if (result != null)
            {
                if (sources != null && sources.Count > 0)
                {
                    var names = new List<string>();
                    for (int i = 0; i < sources.Count; i++)
                    {
                        var s = sources[i];
                        if (s == null || s.controller == null) continue;
                        string entry = s.controller.name + "（" + s.source +
                                       (string.IsNullOrEmpty(s.location) ? "" : " @ " + s.location) + "）";
                        names.Add(entry);
                    }
                    if (names.Count > 0)
                        result.notes.Add("FX 来源 " + names.Count + " 个：" + JoinNames(names));
                }
            }
            return result;
        }

        // ── 平铺菜单构造 ────────────────────────────────────────────────────

        // 按用户现有 VRCExpressionsMenu.asset 的写法构造平铺控件：
        //   每组参数 = 1 个「参数名 = 0」关闭 / 复位项 + 该组所有形态键 Toggle（按数值升序）。
        //   例：fase(0), Angry(1), Cry(2), eye(0), Eyes-Star(1), Eyes-Love(2), Eyes-Cry(3)
        private static List<VRCExpressionsMenu.Control> BuildFlatToggleControls(List<MenuParamGroupSpec> groups)
        {
            var controls = new List<VRCExpressionsMenu.Control>();
            if (groups == null) return controls;

            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (g == null || string.IsNullOrEmpty(g.paramName)) continue;

                // 参数名本身 = 0：一键关闭 / 复位这一组
                controls.Add(MakeToggleControl(TrimLabel(g.paramName, MaxLabelLength), g.paramName, 0));

                if (g.values == null) continue;
                var sorted = new List<MenuParamValueSpec>(g.values);
                sorted.Sort((a, b) => (a != null ? a.value : 0).CompareTo(b != null ? b.value : 0));
                for (int v = 0; v < sorted.Count; v++)
                {
                    var item = sorted[v];
                    if (item == null) continue;
                    if (item.value == 0) continue; // 0 已由上面的参数名复位项占位
                    controls.Add(MakeToggleControl(TrimLabel(item.label, MaxLabelLength), g.paramName, item.value));
                }
            }
            return controls;
        }

        // 从第一页开始（firstPage 可为 null），用 PlanPageItemCounts 排成最多 8 格/页的页链。
        // 续页 / Main 文件名带上 Avatar 标识，避免多 Avatar 共用同一输出文件夹时互相清理或串用。
        private static string MainSubMenuFileName(string ownerTag)
        {
            return MenuPrefix + ownerTag + "_Main.asset";
        }

        private static string PageFileName(string ownerTag, int pageNumber)
        {
            return MenuPrefix + ownerTag + "_Page" + pageNumber + ".asset";
        }

        private static string AutoPageFileName(string ownerTag, int pageNumber)
        {
            return MenuPrefix + ownerTag + "_AutoPage" + pageNumber + ".asset";
        }

        private static bool IsSameOrInsideFolder(string path, string folder)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(folder)) return false;
            if (string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)) return true;
            return path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
        }

        // 资产是否位于输出文件夹之外（不存在 / 无路径的临时对象返回 false）。
        private static bool IsAssetOutsideFolder(UnityEngine.Object asset, string outputFolder)
        {
            if (asset == null) return false;
            string path = NormalizeAssetPath(AssetDatabase.GetAssetPath(asset));
            if (string.IsNullOrEmpty(path)) return false;
            return !IsSameOrInsideFolder(path, NormalizeFolder(outputFolder));
        }

        // 跨页时在上一页末尾放一个「下一页」SubMenu 指向下一页。
        // 自动套总菜单分支专用：第一页 ShapeKeyMenu_<Avatar>_Main.asset，后续页 ShapeKeyMenu_<Avatar>_AutoPageN.asset，
        // 与普通分页链 ShapeKeyMenu_<Avatar>_PageN.asset 分开命名，避免两种模式/多个 Avatar 互相复用或覆盖。
        // 「重命名」/「删除」时 forceUnique=true：续页也走 MakeUniqueAssetPath，旧资产一个字节不动。
        private static int FillFlatMenuPages(VRCExpressionsMenu firstPage,
            List<VRCExpressionsMenu.Control> items, string outputFolder, int firstContinuationNumber,
            VRCExpressionParameters expParams, ExprSyncResult r, string ownerTag, bool forceUnique = false)
        {
            var pageCounts = PlanPageItemCounts(items.Count);
            if (pageCounts.Count == 0)
            {
                if (firstPage != null) BeginRebuildOwnedMenu(firstPage, expParams);
                return 0;
            }

            var pages = new List<VRCExpressionsMenu>(pageCounts.Count);
            if (firstPage != null)
            {
                BeginRebuildOwnedMenu(firstPage, expParams);
                pages.Add(firstPage);
            }
            int firstCreatedIndex = pages.Count;
            while (pages.Count < pageCounts.Count)
            {
                int pageNumber = firstContinuationNumber + (pages.Count - firstCreatedIndex);
                string fileName = AutoPageFileName(ownerTag, pageNumber);
                var page = GetOrCreateOwnMenu(outputFolder, fileName, expParams, r, forceUnique);
                BeginRebuildOwnedMenu(page, expParams);
                pages.Add(page);
            }

            PopulateFlatPages(pages, pageCounts, items);
            return pageCounts.Count;
        }

        // 新建从 firstPageNumber 开始编号的平铺页链（<Avatar>_Page2 / Page3 ...），返回第一页。
        private static VRCExpressionsMenu BuildFlatPageChain(List<VRCExpressionsMenu.Control> items,
            string outputFolder, int firstPageNumber, VRCExpressionParameters expParams, ExprSyncResult r,
            out int pageCount, string ownerTag, bool forceUnique = false)
        {
            var pageCounts = PlanPageItemCounts(items.Count);
            pageCount = pageCounts.Count;
            if (pageCounts.Count == 0) return null;

            var pages = new List<VRCExpressionsMenu>(pageCounts.Count);
            for (int p = 0; p < pageCounts.Count; p++)
            {
                string fileName = PageFileName(ownerTag, firstPageNumber + p);
                var page = GetOrCreateOwnMenu(outputFolder, fileName, expParams, r, forceUnique);
                BeginRebuildOwnedMenu(page, expParams);
                pages.Add(page);
            }
            PopulateFlatPages(pages, pageCounts, items);
            return pages[0];
        }

        private static void PopulateFlatPages(List<VRCExpressionsMenu> pages,
            List<int> pageCounts, List<VRCExpressionsMenu.Control> items)
        {
            int idx = 0;
            for (int p = 0; p < pages.Count && p < pageCounts.Count; p++)
            {
                var page = pages[p];
                int take = pageCounts[p];
                for (int k = 0; k < take; k++)
                    page.controls.Add(items[idx++]);

                if (p < pages.Count - 1)
                    page.controls.Add(MakeSubMenuControl("下一页", pages[p + 1]));

                EditorUtility.SetDirty(page);
            }
        }

        // 纯计算：每页放多少个「内容项」（不含「下一页」占位）。
        // 规则：一页最多 8 个控件；后面还有内容时本页只放 7 项 + 1 个「下一页」，最后一页最多 8 项。
        private static List<int> PlanPageItemCounts(int totalItems)
        {
            var result = new List<int>();
            int remaining = totalItems;
            while (remaining > 0)
            {
                bool hasNext = remaining > MaxControls;
                int take = hasNext ? MaxControls - 1 : remaining;
                result.Add(take);
                remaining -= take;
            }
            return result;
        }

        private static VRCExpressionsMenu GetOrCreateOwnMenu(string outputFolder, string fileName,
            VRCExpressionParameters expParams, ExprSyncResult r, bool forceUnique = false)
        {
            string path = outputFolder + "/" + fileName;
            VRCExpressionsMenu menu = null;

            if (forceUnique)
            {
                path = MakeUniqueAssetPath(outputFolder, fileName);
            }
            else
            {
                menu = AssetDatabase.LoadAssetAtPath<VRCExpressionsMenu>(path);
            }

            if (menu == null)
            {
                if (!forceUnique && AssetDatabase.LoadMainAssetAtPath(path) != null)
                {
                    path = AssetDatabase.GenerateUniqueAssetPath(path);
                }

                menu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
                menu.controls = new List<VRCExpressionsMenu.Control>();
                menu.Parameters = expParams;
                AssetDatabase.CreateAsset(menu, path);
                r.menuAssetsCreated++;
            }

            return menu;
        }

        // 生成不与现有资产冲突的新文件名：Name.asset → Name_1.asset → Name_2.asset ...
        private static string MakeUniqueAssetPath(string folder, string fileName)
        {
            fileName = Path.GetFileName(fileName);
            string baseName = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string path = folder + "/" + fileName;
            int n = 1;
            while (AssetDatabase.LoadMainAssetAtPath(path) != null)
            {
                path = folder + "/" + baseName + "_" + n + ext;
                n++;
            }
            return path;
        }

        private static void BeginRebuildOwnedMenu(VRCExpressionsMenu menu, VRCExpressionParameters expParams)
        {
            if (menu == null) return;
            Undo.RecordObject(menu, "重建形态键子菜单");
            if (menu.controls == null) menu.controls = new List<VRCExpressionsMenu.Control>();
            else menu.controls.Clear();
            menu.Parameters = expParams;
        }

        // ── 控件工厂 ────────────────────────────────────────────────────────

        private static VRCExpressionsMenu.Control MakeToggleControl(string label, string paramName, int value)
        {
            return new VRCExpressionsMenu.Control
            {
                name = label,
                icon = null,
                type = VRCExpressionsMenu.Control.ControlType.Toggle,
                parameter = new VRCExpressionsMenu.Control.Parameter { name = paramName },
                value = value,
                style = VRCExpressionsMenu.Control.Style.Style1,
                subMenu = null,
                subParameters = new VRCExpressionsMenu.Control.Parameter[0],
                labels = new VRCExpressionsMenu.Control.Label[0]
            };
        }

        private static VRCExpressionsMenu.Control MakeSubMenuControl(string label, VRCExpressionsMenu subMenu)
        {
            return new VRCExpressionsMenu.Control
            {
                name = label,
                icon = null,
                type = VRCExpressionsMenu.Control.ControlType.SubMenu,
                parameter = new VRCExpressionsMenu.Control.Parameter { name = "" },
                value = 0f,
                style = VRCExpressionsMenu.Control.Style.Style1,
                subMenu = subMenu,
                subParameters = new VRCExpressionsMenu.Control.Parameter[0],
                labels = new VRCExpressionsMenu.Control.Label[0]
            };
        }

        // ── 工具函数 ────────────────────────────────────────────────────────

        // 预览用：融合模式下将会移除/重建多少个「能确认是本工具生成的」控件。
        // 仅供弹窗展示；真正执行时同样使用这组指纹规则，用户自定义控件不会被计入。
        public static int CountOwnControlsToRemove(VRCAvatarDescriptor descriptor, List<MenuParamGroupSpec> groups)
        {
            if (descriptor == null || descriptor.expressionsMenu == null || groups == null) return 0;
            var existingByName = new Dictionary<string, VRCExpressionParameters.Parameter>();
            var paramList = new List<VRCExpressionParameters.Parameter>();
            var expParams = descriptor.expressionParameters;
            if (expParams != null && expParams.parameters != null)
            {
                for (int i = 0; i < expParams.parameters.Length; i++)
                {
                    var p = expParams.parameters[i];
                    if (p == null) continue;
                    paramList.Add(p);
                    if (!string.IsNullOrEmpty(p.name) && !existingByName.ContainsKey(p.name))
                        existingByName[p.name] = p;
                }
            }

            var knownNames = new HashSet<string>(existingByName.Keys);
            int simCount = paramList.Count;
            int usedCost = expParams != null ? SafeCalcTotalCost(expParams, paramList) : 0;
            int maxCount = VRCExpressionParameters.MAX_PARAMETER_COUNT;
            int maxCost = VRCExpressionParameters.MAX_PARAMETER_COST;
            bool canDynamicBits = HasIntBitWidthField();

            var eligible = new List<MenuParamGroupSpec>();
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (g == null || string.IsNullOrEmpty(g.paramName) || g.values == null || g.values.Count == 0) continue;
                VRCExpressionParameters.Parameter existing;
                if (existingByName.TryGetValue(g.paramName, out existing))
                {
                    if (existing.valueType != VRCExpressionParameters.ValueType.Int)
                        continue; // 与 Sync 一致：同名非 Int 参数的组会被跳过，不计入预计值
                    eligible.Add(g);
                    continue;
                }
                if (knownNames.Contains(g.paramName))
                {
                    eligible.Add(g);
                    continue;
                }
                int needBits = canDynamicBits ? ComputeIntBitWidthForGroup(g) : 8;
                if (simCount >= maxCount || usedCost + needBits > maxCost)
                    continue; // 与 Sync 一致：预算 / 数量超限的组会被跳过，不计入预计值
                simCount++;
                usedCost += needBits;
                knownNames.Add(g.paramName);
                eligible.Add(g);
            }
            if (eligible.Count == 0) return 0;

            var expected = BuildFlatToggleControls(eligible);
            var visited = new HashSet<VRCExpressionsMenu>();
            return CountOwnControlsInMenu(descriptor.expressionsMenu, expected, visited);
        }

        // 递归统计根菜单以及其下所有自有子菜单（例如 AutoRoot 里的 Main 页）中会被重建的控件。
        private static int CountOwnControlsInMenu(VRCExpressionsMenu menu,
            List<VRCExpressionsMenu.Control> expected, HashSet<VRCExpressionsMenu> visited)
        {
            if (menu == null || !visited.Add(menu) || menu.controls == null) return 0;
            int count = 0;
            for (int i = 0; i < menu.controls.Count; i++)
            {
                var c = menu.controls[i];
                if (c == null) continue;
                if (IsOwnGeneratedSubMenuEntry(c) || IsOwnGeneratedToggle(c, expected)) count++;
                if (c.type == VRCExpressionsMenu.Control.ControlType.SubMenu &&
                    c.subMenu != null && IsOwnMenuAsset(c.subMenu))
                    count += CountOwnControlsInMenu(c.subMenu, expected, visited);
            }
            return count;
        }

        // 是否是本工具生成的「形态键」/「下一页」子菜单入口（名称 + 指向自有菜单或空）。
        private static bool IsOwnGeneratedSubMenuEntry(VRCExpressionsMenu.Control c)
        {
            if (c == null || c.type != VRCExpressionsMenu.Control.ControlType.SubMenu) return false;
            if (c.name != EntryName && c.name != "下一页") return false;
            if (c.subMenu == null) return true;
            return IsOwnMenuAsset(c.subMenu);
        }

        // Toggle 指纹匹配：类型、名称、参数名、数值、图标为空、Style1、无子参数/标签都与本工具生成的一致。
        private static bool IsOwnGeneratedToggle(VRCExpressionsMenu.Control c, List<VRCExpressionsMenu.Control> expected)
        {
            if (c == null || expected == null) return false;
            if (c.type != VRCExpressionsMenu.Control.ControlType.Toggle) return false;
            if (c.icon != null || c.parameter == null) return false;
            if (c.subParameters != null && c.subParameters.Length > 0) return false;
            if (c.labels != null && c.labels.Length > 0) return false;

            for (int i = 0; i < expected.Count; i++)
            {
                var e = expected[i];
                if (e == null || e.parameter == null) continue;
                if (e.name == c.name &&
                    e.parameter.name == c.parameter.name &&
                    e.style == c.style &&
                    Mathf.Abs(e.value - c.value) < 0.001f)
                    return true;
            }
            return false;
        }

        // 只清理属于当前 Avatar 命名空间的旧续页（ShapeKeyMenu_<Avatar>_PageN / _AutoPageN / _Main），
        // 且必须不再被最终菜单树引用；带 _1 等后缀的「重命名」快照、其它 Avatar 的页不在清理范围内。
        private static void CleanupUnusedOwnPages(string outputFolder, VRCExpressionsMenu finalRoot,
            string ownerTag, ExprSyncResult r)
        {
            if (finalRoot == null) return;
            if (!AssetDatabase.IsValidFolder(outputFolder)) return;
            try
            {
                var reachable = new HashSet<VRCExpressionsMenu>();
                var stack = new Stack<VRCExpressionsMenu>();
                stack.Push(finalRoot);
                while (stack.Count > 0)
                {
                    var m = stack.Pop();
                    if (m == null || !reachable.Add(m)) continue;
                    if (m.controls == null) continue;
                    for (int i = 0; i < m.controls.Count; i++)
                    {
                        var c = m.controls[i];
                        if (c != null && c.type == VRCExpressionsMenu.Control.ControlType.SubMenu && c.subMenu != null)
                            stack.Push(c.subMenu);
                    }
                }

                var removed = new List<string>();
                foreach (string guid in AssetDatabase.FindAssets("t:ScriptableObject", new[] { outputFolder }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(path) || AssetDatabase.IsValidFolder(path)) continue;
                    string fileName = Path.GetFileName(path);
                    if (!IsGeneratedOwnPageFileName(fileName, ownerTag)) continue;

                    var menu = AssetDatabase.LoadMainAssetAtPath(path) as VRCExpressionsMenu;
                    if (menu == null || reachable.Contains(menu)) continue;
                    if (AssetDatabase.DeleteAsset(path)) removed.Add(fileName);
                    else r.warnings.Add("清理旧续页失败（已跳过）：" + path);
                }

                if (removed.Count > 0)
                {
                    removed.Sort(StringComparer.Ordinal);
                    r.notes.Add("已清理不再被菜单树引用的旧续页：" + string.Join("、", removed.ToArray()));
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[菜单与参数同步] 清理旧续页失败：" + ex.Message);
            }
        }

        private static bool IsGeneratedOwnPageFileName(string fileName, string ownerTag)
        {
            if (string.IsNullOrEmpty(fileName) || string.IsNullOrEmpty(ownerTag)) return false;
            if (string.Equals(fileName, MenuPrefix + ownerTag + "_Main.asset", StringComparison.OrdinalIgnoreCase)) return true;
            return IsPrefixWithDigits(fileName, MenuPrefix + ownerTag + "_Page") ||
                   IsPrefixWithDigits(fileName, MenuPrefix + ownerTag + "_AutoPage");
        }

        private static bool IsPrefixWithDigits(string fileName, string prefix)
        {
            if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            if (!fileName.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) return false;
            int len = fileName.Length - prefix.Length - ".asset".Length;
            if (len <= 0) return false;
            for (int i = 0; i < len; i++)
            {
                if (!char.IsDigit(fileName[prefix.Length + i])) return false;
            }
            return true;
        }

        // 自动总菜单识别：文件名以 ShapeKeyExpressionsMenu_AutoRoot_ 开头且能在里面找到「原有菜单」入口。
        private static bool IsAutoRootMenu(VRCExpressionsMenu menu)
        {
            if (menu == null) return false;
            string path = AssetDatabase.GetAssetPath(menu);
            if (string.IsNullOrEmpty(path)) return false;
            string fileName = Path.GetFileName(path);
            return fileName.StartsWith(GeneratedRootMenuPrefix + "AutoRoot_", StringComparison.OrdinalIgnoreCase);
        }

        private static VRCExpressionsMenu FindOriginalMenuInAutoRoot(VRCExpressionsMenu wrapper)
        {
            if (wrapper == null || wrapper.controls == null) return null;
            for (int i = 0; i < wrapper.controls.Count; i++)
            {
                var c = wrapper.controls[i];
                if (c == null) continue;
                if (c.type == VRCExpressionsMenu.Control.ControlType.SubMenu &&
                    c.name == "原有菜单" && c.subMenu != null)
                    return c.subMenu;
            }
            return null;
        }

        private static bool IsOwnMenuAsset(VRCExpressionsMenu menu)
        {
            if (menu == null) return false;
            string path = AssetDatabase.GetAssetPath(menu);
            if (string.IsNullOrEmpty(path)) return false;

            // 只按文件名前缀识别本工具生成的子菜单资产（不要求必须在原输出文件夹，移动过也能识别）
            string fileName = Path.GetFileName(path);
            return fileName.StartsWith(MenuPrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static void ValidateOwnedMenuTree(VRCExpressionsMenu root,
            HashSet<string> managedParams, VRCExpressionParameters expParams, ExprSyncResult r)
        {
            var visited = new HashSet<VRCExpressionsMenu>();
            var stack = new Stack<VRCExpressionsMenu>();
            if (root != null) stack.Push(root);

            while (stack.Count > 0)
            {
                var menu = stack.Pop();
                if (menu == null || !visited.Add(menu)) continue;

                int count = menu.controls != null ? menu.controls.Count : 0;
                if (count > MaxControls)
                    r.warnings.Add($"内部校验：「{menu.name}」页有 {count} 个控件，超过 VRChat 上限 {MaxControls}。");

                if (menu.controls == null) continue;
                for (int i = 0; i < menu.controls.Count; i++)
                {
                    var c = menu.controls[i];
                    if (c == null) continue;

                    if (c.type == VRCExpressionsMenu.Control.ControlType.SubMenu)
                    {
                        // 只继续检查本工具生成的续页；用户原有 SubMenu（如 GoGoLoco）保持原样不深入校验
                        if (c.subMenu != null && IsOwnMenuAsset(c.subMenu)) stack.Push(c.subMenu);
                        continue;
                    }

                    if (c.type == VRCExpressionsMenu.Control.ControlType.Toggle)
                    {
                        string pName = c.parameter != null ? c.parameter.name : "";
                        if (managedParams != null && managedParams.Contains(pName) && !HasParameter(expParams, pName))
                            r.warnings.Add($"内部校验：控件「{c.name}」引用了参数表里不存在的参数「{pName}」。");
                    }
                }
            }
        }

        private static bool HasParameter(VRCExpressionParameters expParams, string name)
        {
            if (expParams == null || expParams.parameters == null) return false;
            for (int i = 0; i < expParams.parameters.Length; i++)
            {
                var p = expParams.parameters[i];
                if (p != null && p.name == name) return true;
            }
            return false;
        }

        private static int SafeCalcTotalCost(VRCExpressionParameters expParams,
            List<VRCExpressionParameters.Parameter> fallbackList)
        {
            try
            {
                if (expParams != null) return expParams.CalcTotalCost();
            }
            catch
            {
                // 忽略，走下面的手算兜底
            }

            int total = 0;
            for (int i = 0; i < fallbackList.Count; i++)
            {
                var p = fallbackList[i];
                if (p == null) continue;
                total += EstimateParameterCost(p);
            }
            return total;
        }

        // 当前组里扫描到的最大数值（含负值时按最坏情况 255 处理，直接给满 8 位）
        private static int GetGroupMaxValue(MenuParamGroupSpec g)
        {
            int max = 0;
            if (g != null && g.values != null)
            {
                for (int i = 0; i < g.values.Count; i++)
                {
                    var v = g.values[i];
                    if (v == null) continue;
                    if (v.value < 0) return 255;
                    if (v.value > max) max = v.value;
                }
            }
            return max;
        }

        // SDK 3.10.6 支持动态位宽：Int 最小 2 位，按组内最大数值取 ceil(log2(max+1))，上限 8 位。
        // 例：0~2 只要 2 位（可表示 0~3），0~5 需要 3 位（0~7）。
        private static int ComputeIntBitWidthForGroup(MenuParamGroupSpec g)
        {
            int max = GetGroupMaxValue(g);
            int bits = 2;
            while (bits < 8 && ((1 << bits) - 1) < max) bits++;
            return bits;
        }

        // 读取现有 Int 参数实际使用位宽（旧 SDK 没有 bitWidth 字段时按 8 位保守处理）。
        private static int TryGetIntBitWidth(VRCExpressionParameters.Parameter param)
        {
            if (param == null) return 8;
            try
            {
                var field = typeof(VRCExpressionParameters.Parameter).GetField("bitWidth",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field != null && field.FieldType == typeof(byte))
                {
                    byte b = (byte)field.GetValue(param);
                    if (b >= 2 && b <= 8) return b;
                }
            }
            catch { }
            return 8;
        }

        private static int EstimateParameterCost(VRCExpressionParameters.Parameter p)
        {
            if (p == null) return 0;
            var type = p.GetType();
            var method = type.GetMethod("GetBitWidth", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (method != null && method.ReturnType == typeof(int))
            {
                try { return (int)method.Invoke(p, null); } catch { }
            }
            if (p.valueType == VRCExpressionParameters.ValueType.Bool) return 1;
            return 8;
        }

        private static bool HasIntBitWidthField()
        {
            try
            {
                var field = typeof(VRCExpressionParameters.Parameter).GetField("bitWidth",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return field != null && field.FieldType == typeof(byte);
            }
            catch { return false; }
        }

        private static void TrySetBitWidth(VRCExpressionParameters.Parameter param, byte width)
        {
            if (param == null) return;
            try
            {
                var field = typeof(VRCExpressionParameters.Parameter).GetField("bitWidth",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field != null && field.FieldType == typeof(byte))
                    field.SetValue(param, width);
            }
            catch
            {
                // 旧版 SDK 没有动态位宽字段时忽略
            }
        }

        private static string NormalizeFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return "";
            folder = folder.Trim().Replace("\\", "/").TrimEnd('/');
            return folder;
        }

        private static bool IsValidAssetsFolder(string folder)
        {
            return !string.IsNullOrEmpty(folder) &&
                   (folder == "Assets" || folder.StartsWith("Assets/", StringComparison.Ordinal));
        }

        public static string SafeDescriptorName(VRCAvatarDescriptor descriptor)
        {
            string n = descriptor != null ? descriptor.name : null;
            n = SanitizeFileName(string.IsNullOrEmpty(n) ? "Avatar" : n);
            return string.IsNullOrEmpty(n) ? "Avatar" : n;
        }

        // 续页 / Main 文件名用：Avatar 名 + 稳定短哈希（由 GlobalObjectId 或场景路径 + 层级路径计算）。
        // 这样两个同名 Avatar 共用同一输出文件夹时也不会互相清理。
        private static string OwnerPageTag(VRCAvatarDescriptor descriptor)
        {
            string baseName = SafeDescriptorName(descriptor);
            string identity = "";
            try
            {
                identity = GlobalObjectId.GetGlobalObjectIdSlow(descriptor).ToString();
            }
            catch { }
            if (string.IsNullOrEmpty(identity))
            {
                var sb = new StringBuilder();
                Transform t = descriptor != null ? descriptor.transform : null;
                while (t != null)
                {
                    sb.Insert(0, "/" + t.name);
                    t = t.parent;
                }
                identity = (descriptor != null ? AssetDatabase.GetAssetPath(descriptor.gameObject) : "") + "|" + sb;
            }
            else
            {
                // GlobalObjectId 对「同一个 Prefab 的多个实例」在编辑模式下可能返回 Prefab 资产自身的 ID。
                // 给 Prefab 实例额外拼接所在场景路径 + 带兄弟序号的层级路径，避免同名同 Prefab 的两个实例撞 tag。
                try
                {
                    if (descriptor != null && PrefabUtility.IsPartOfPrefabInstance(descriptor.gameObject))
                    {
                        var sb = new StringBuilder();
                        Transform t = descriptor.transform;
                        while (t != null)
                        {
                            sb.Insert(0, "/" + t.name + "#" + t.GetSiblingIndex());
                            t = t.parent;
                        }
                        string scenePath = descriptor.gameObject.scene.IsValid() ? descriptor.gameObject.scene.path : "";
                        identity += "|" + scenePath + "|" + sb;
                    }
                }
                catch { }
            }

            uint hash = 2166136261u;
            for (int i = 0; i < identity.Length; i++)
            {
                hash ^= identity[i];
                hash *= 16777619u;
            }
            return baseName + "_" + (hash & 0xFFFFFFu).ToString("X6");
        }

        private static void EnsureFolder(string path)
        {
            path = path.TrimEnd('/');
            if (AssetDatabase.IsValidFolder(path)) return;
            string parent = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(parent)) return;
            parent = parent.Replace("\\", "/");
            string name = Path.GetFileName(path);
            if (parent != "Assets" && !AssetDatabase.IsValidFolder(parent)) EnsureFolder(parent);
            if (!AssetDatabase.IsValidFolder(path)) AssetDatabase.CreateFolder(parent, name);
        }

        private static string TrimLabel(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text)) return "未命名";
            text = text.Trim();
            if (text.Length <= maxLength) return text;
            return text.Substring(0, Mathf.Max(1, maxLength - 1)) + "…";
        }

        private static string JoinNames(List<string> names)
        {
            if (names == null || names.Count == 0) return "";
            return string.Join("、", names.ToArray());
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Param";
            name = name.Trim();
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool bad = c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' ||
                           c == '<' || c == '>' || c == '|' || Array.IndexOf(invalid, c) >= 0;
                sb.Append(bad ? '_' : c);
            }
            string result = sb.ToString().Trim(' ', '.');
            if (result.Length > 32) result = result.Substring(0, 32);
            return string.IsNullOrEmpty(result) ? "Param" : result;
        }
    }
}