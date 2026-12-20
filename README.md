# VRChat 表达式菜单与参数生成器（ShapeKeyExpressionsMenuGenerator）

Unity 编辑器插件：读取 Avatar 的 FX 来源，自动识别「Int 参数 → 形态键开关」层，一键生成 / 合并 VRChat 的表达式轮盘菜单（`VRCExpressionsMenu`）与同步参数（`VRCExpressionParameters`）。

独立插件：**不依赖、不修改「形态键开关动画生成器」，不碰动画与 Controller**。当前版本 **v1.0.0**。

▶ 演示视频（B 站）：https://www.bilibili.com/video/BV11rUjzFEbC/

## 功能特性

- **自动识别开关层**：只认标准形态键开关层 —— 同一 Layer 里同时有 `Off` / `On` 两个状态，`Off → On` 的转换条件是 `Int 参数 Equals(数值 ≥ 1)`，`On → Off` 是 `NotEqual(同一数值)`。GoGoLoco 等其它 FX 层不会误伤
- **FX 来源自动找全**：Descriptor 的 FX 槽 + 层级里 `layerType = FX` 的 Modular Avatar Merge Animator；多个来源一起扫描聚合（同一参数同数值的标签合并为 `A + B`）
- **平铺布局**：不额外套「形态键」分组子菜单，直接往根菜单写 Toggle —— 每个参数先放 1 个「参数名 = 0」复位项，再按数值升序放形态键项，跟手写 `VRCExpressionsMenu.asset` 的顺序一致
- **自动分页**：每页 8 格，放不下自动挂「下一页」续页；续页按 Avatar 标识 + 短哈希命名，同名 Avatar 共用输出文件夹也不会互相清理
- **满格兜底**：根菜单原有控件已占满 8 格时，自动新建总菜单（「原有菜单」+「形态键」两页），原菜单一个控件不动，后续融合也保持这两层结构
- **三种冲突方案**：输出文件夹里已有同类资产（或 Descriptor 引用了文件夹外的同类资产）时，先弹红黑「非常事態」确认窗，三选一：
  - **删除**：删掉输出文件夹内已扫描到的全部同类菜单 / 参数资产后重新生成（不备份、不可恢复）
  - **融合**（默认）：保留已有参数与手工控件，只重建能确认为本工具生成的旧项
  - **重命名**：旧资产一个字节不动，本次生成的全部资产改用 `_1`、`_2`… 新文件名并改挂 Descriptor
  - 确认窗必须三步解锁：勾选知悉 → 手打「删除 / 融合 / 重命名」关键字 → 按住 2.6 秒
- **不碰别人的东西**：已有参数（顺序、字段）全部保留，只为识别到的参数追加缺失的 Int 参数；原有菜单控件（如 GoGoLoco 子菜单）原样保留
- **动态位宽**：新增 Int 参数按组内最大值计算 `bitWidth = ceil(log2(max+1))`（最小 2 位、最大 8 位），并按 256 位预算检查
- **不制造假同步**：FX 来源里没识别到任何开关层时锁定生成按钮，不写任何资产、不改 Descriptor
- **主菜单标注**：同步完成后用「★ 主菜单（挂载目标）★」标出主菜单，并在 Project 窗口自动选中高亮
- **内置字集**：确认窗字体为思源宋体两套子集化字重（标题 / 横幅 / 按钮用 Heavy、正文用 Regular，约 225 KB + 约 222 KB = 约 447 KB），不依赖本机字体

## 环境要求

- VRChat Avatars SDK 3.x（已用 Unity 2022.3.22f1 + VRChat Avatars SDK 3.10.6 编译通过：0 错误、0 警告）
- 可选：Modular Avatar（只通过反射识别 `layerType = FX` 的 Merge Animator，不硬依赖它的程序集）
- 不需要安装「形态键开关动画生成器」：它管开关动画，本插件管菜单与参数，两者独立

## 安装

任选其一：

1. 到 [Releases](../../releases) 下载 `ShapeKeyExpressionsMenuGenerator.unitypackage`，双击后在 Unity 导入窗口点 **Import**；
2. 或把 `Source/Editor/` 里的三个 `.cs` 文件和两套内置字集 `SourceHanSerifSC-Heavy-SC.ttf`、`SourceHanSerifSC-Regular-SC.ttf` 复制到工程中任意名为 `Editor` 的文件夹下（字体需与脚本同目录）。

导入后菜单入口：`Tools > VRChat 表达式菜单与参数生成器`。

## 使用步骤

1. 打开 `Tools > VRChat 表达式菜单与参数生成器`；
2. **步骤 1**：把 Avatar（根物体或任意子物体）拖进 `Avatar` 字段，自动找到它（或父级）上的 `VRCAvatarDescriptor`；
3. **步骤 2**：默认自动读取 FX 来源，窗口会列出识别到的来源（也可勾选「手动指定 Controller」）；
4. **步骤 3**：先在下拉菜单选「已有同类资产时」的处理方式（默认**融合**），再确认输出文件夹（默认 `Assets/ShapeKeyExpressions`）；
5. 核对「识别结果预览」里的参数组、数值和标签；
6. 点「生成 / 同步菜单与参数」。若输出文件夹已有同类资产，会先弹出高危确认窗；完成后弹窗会报告新增了哪些参数、生成了哪些菜单、有没有提示或警告。

## 生成的资产

| 资产 | 文件名 |
|---|---|
| 参数表（新建时） | `ShapeKeyExpressionParameters.asset` |
| 根菜单（新建时） | `ShapeKeyExpressionsMenu_<Avatar名>.asset` |
| 根菜单满 8 格时的总菜单 | `ShapeKeyExpressionsMenu_AutoRoot_<Avatar名>.asset` |
| 平铺续页 | `ShapeKeyMenu_<Avatar>_<短哈希>_Page2.asset`、`Page3`…… |
| 根菜单满格兜底时的形态键首页 / 续页 | `ShapeKeyMenu_<Avatar>_<短哈希>_Main.asset` / `_AutoPageN.asset` |

## 限制与注意

- 首次使用请在空工程或备份过的工程里试；同步会直接改 Descriptor、参数表与菜单资产，生成过程不能靠 Ctrl+Z 回退。
- 「删除」不备份、不进回收站，且作用于输出文件夹内**所有**同类资产（不区分是否由本工具生成）；不要把输出文件夹设成存放别人菜单 / 参数的公共目录。
- 输出文件夹必须在项目 `Assets` 内；不存在的目录会在生成前自动创建。
- 不创建 `ModularAvatarParameters` / `ModularAvatarMenuInstaller`，也不把 MA 在构建时追加的参数预算 / 菜单控件算进 256 位检查（用 MA 装其它菜单 / 参数时请自己留出余量）。
- 复制 Avatar、换场景或移动 Prefab 实例后短哈希会变化，会新建一套续页，旧页成为孤儿文件（不会被误删，需要时手动清理）。
- 本版为首次公开版本：确认窗字体、长按解锁与下拉交互属 Unity 编辑器 GUI 行为，建议先在测试工程里点一遍再对正式 Avatar 使用。

完整规则、冲突三方案细节与公开 API 见 `docs/` 目录：

- `docs/VRChat表达式菜单与参数生成器使用说明书（独立插件版）.docx`（Word 说明书，推荐）
- `docs/使用说明（独立插件版）.md`（Markdown 版）

## 目录结构

- `Source/Editor/`
  - `ShapeKeyExpressionsTool.cs`：引擎 + 公开 API（可被整合器插件直接调用）
  - `ShapeKeyExpressionsMenuWindow.cs`：独立编辑器窗口
  - `ShapeKeyExpressionsConflictWindow.cs`：输出文件夹已有同类资产时的高危确认窗
  - `SourceHanSerifSC-Heavy-SC.ttf`：内置字集（思源宋体 Heavy，标题 / 横幅 / 按钮用，子集化约 225 KB）
  - `SourceHanSerifSC-Regular-SC.ttf`：内置字集（思源宋体 Regular，正文用，子集化约 222 KB）
- `docs/`：使用说明书（docx）与使用说明（md）
- `CHANGELOG.md`：更新日志
- `THIRD_PARTY_NOTICES.md`：第三方许可声明（思源宋体子集，SIL OFL 1.1）

## 反馈

Issue 或 B 站私信均可。作者平时上学不常在线，反馈集中在周末或假期整理修复，改完更新版本。

## 许可证

本项目基于 **GPL-3.0-or-later** 许可证开源，详见 [LICENSE](LICENSE)。
你可以自由使用、修改与再分发；衍生作品须以相同许可证开源并保留署名。
软件按「原样」提供，不附带任何担保。

随包分发的内置字体为思源宋体（Source Han Serif SC）的子集，采用 **SIL OFL 1.1** 许可，详见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 作者

郭柯男（GitHub：[@damai-tea](https://github.com/damai-tea)）