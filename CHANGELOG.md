# 更新日志（CHANGELOG）

## v1.0.0 — 2026-12-19

首个公开版本。

### 新增

- 独立编辑器窗口：`Tools > VRChat 表达式菜单与参数生成器`
- 自动识别 FX 来源：Descriptor 的 FX 槽 + 层级里 `layerType = FX` 的 Modular Avatar Merge Animator（多来源聚合扫描）
- 开关层识别：`Off` / `On` 状态 + `Int 参数 Equals(数值)` / `NotEqual(数值)` 严格匹配，不误伤其它 FX 层
- `VRCExpressionParameters`：保留已有参数，只为识别到的参数追加缺失的 Int 参数；位宽按组内最大值动态计算（2～8 位）；检查 256 位预算与参数数量上限；自动置 `customExpressions = true`
- `VRCExpressionsMenu`：平铺布局（每组先放「参数名 = 0」复位项，再按数值升序放形态键项）；保留原有控件（如 GoGoLoco 子菜单）；同参数同数值的标签合并为 `A + B`
- 自动分页：每页 8 格，超出时自动创建「下一页」续页；续页按 Avatar 标识 + 短哈希隔离命名（`ShapeKeyMenu_<Avatar>_<短哈希>_PageN`）
- 根菜单被原有控件占满 8 格时：自动新建总菜单（「原有菜单」+「形态键」两页），后续融合保持两层结构
- 冲突处理三方案：删除 / 融合（默认）/ 重命名；红黑「非常事態」高危确认窗，需 勾选知悉 → 手打关键字 → 按住 2.6 秒 三步解锁
- 融合：按指纹只重建本工具生成的旧控件，用户自定义控件与手工添加项保留；清理不再被引用的自有续页
- 同步结果「★ 主菜单（挂载目标）★」标注，并在 Project 窗口自动选中
- 未识别到任何开关层时锁定生成按钮，不写资产、不改 Descriptor
- 内置字集为思源宋体两套子集化字重：`SourceHanSerifSC-Heavy-SC.ttf`（标题 / 横幅 / 按钮用，约 225 KB）与 `SourceHanSerifSC-Regular-SC.ttf`（正文用，约 222 KB），约 225 KB + 约 222 KB = 约 447 KB；字体保留版权与 SIL OFL 1.1 许可信息（见 THIRD_PARTY_NOTICES.md）
- 公开 API：`VrcExpressionMenuGenerator.ShapeKeyExpressionsTool` 等（供整合器插件直接调用）

### 验证

- 以 Unity 2022.3.22f1 自带 Roslyn 对照 Unity 引擎程序集与 VRChat Avatars SDK 3.10.6（`VRCSDK3A.dll`）编译通过：0 错误、0 警告
- 对编译产物运行单元测试：平铺控件顺序 / 标签 / 参数 / 数值、分页算法（0～60 项）、标签合并（`A + B`）、位宽计算（2 / 3 / 4 / 8 位）、续页命名与归属判断 均通过
- 说明：确认窗字体、长按解锁与下拉交互属 Unity 编辑器 GUI 行为，请先在测试工程里实际点一次

### 已知限制

- 「删除」策略作用于输出文件夹内所有同类资产（不区分是否由本工具生成），不备份、不可恢复
- 不创建 `ModularAvatarParameters` / `ModularAvatarMenuInstaller`，MA 在构建时追加的预算不计入 256 位检查
- 复制 Avatar、换场景或移动 Prefab 实例后短哈希会变，旧续页成为孤儿文件（不误删，需手动清理）