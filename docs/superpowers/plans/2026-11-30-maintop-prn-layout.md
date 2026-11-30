# 从已审核 TIFF 到蒙泰 PRN 的实施计划

**交付目标**　操作员把多个已审核 TIFF 加入一份样品拼版，或从一个已审核 TIFF 生成一排成品。PrintFlow 在蒙泰中按实际尺寸摆图，导出一份可交给操作员的 `.prn`。上机打印由人工完成。

**实施方式**　PrintFlow 计算每份图的坐标和旋转角，蒙泰使用现有设备驱动完成 RIP。沿用 C#/.NET 10、WPF、SQLite、Windows UI Automation 和 Win32。代码接入依据为 `master` 的 `55563dd`。下列任务和实机验收均为待实施项。

> 工程执行可按复选框逐项交付。单会话实施可使用 `superpowers:executing-plans`，分工实施可使用 `superpowers:subagent-driven-development`。

## 已确认的排版规则

| 项目 | 执行规则 |
|---|---|
| 版面 | 默认文件宽 **570 mm**。相邻文件横向或纵向的外框净距至少 **10 mm**，同图重复也按此计算。10 mm 只计在相邻文件之间。首版以 570 mm 可排满、四周无额外工艺留边作为默认预设，实机先核对驱动的可用区域。 |
| 占用范围 | 一份 TIFF 占用其整张画布的物理矩形，透明像素及 W1 白墨都在矩形内。现场已观察到重叠的透明区会遮住另一幅图。导入全画布并保持 100% 实际尺寸。 |
| 方向 | 样品中的每一份均可独立选择 0° 或 90°。成品比较同一图形的两个朝向，每排采用选定方向。90° 交换占用宽高，彩色与 W1 随整个对象旋转。镜像沿用人工参考作业的工位预设。 |
| 高度 | 版高取所有矩形底边的最大值。先满足指定份数、版宽和间距，再比较所占高度。对样品选择试排候选中最低的一版。 |
| 交付 | 一版生成一个 PRN，蒙泰整版输出份数为 **1**。成品需要印几排，由操作员上机决定。输出位置是普通成品目录。 |

## 操作员怎样使用

**样品混排**　从不同任务的已审核尺寸逐个点「加入样品拼版」，填写每款份数。待排清单列出款名、实际宽高和份数。选齐后点「排版并导出 PRN」。同名文件通过各自的审核记录区分。

**成品单排**　在一个已审核尺寸旁点「生成成品单排」。默认按选定方向铺满一排，也可指定本排份数。界面显示「每排几份、方向、版高」。指定数量超过两个方向的单排容量时，显示最大容量并让操作员调整数量。

两种入口均显示实际使用的预设和输出位置。完成状态是「PRN 已导出」，提供「打开所在文件夹」。TIFF 的原有审核与保存流程继续独立使用。

## 实施任务

### 1. 在固定工作站建立人工参照，验证自动化入口

- [ ] 用合成测试图在 PrintFlow 完成正常 TIFF 审核。记录输出 ID、审核 ID、SHA-256、像素尺寸、X/Y 方向 PPI、实际毫米尺寸及 W1。测试文件带方向字母、四角标记、透明边和已知白墨区域。
- [ ] 操作员在蒙泰新建独立作业，把同一组图手工摆一版，选择 `HS 3200 DTF` 和 `FILE`，向普通测试目录导出参考 PRN。分别留一份样品和成品参照。记录版宽/版高、可打印区域、驱动/介质、色彩和白墨预设、镜像位置、比例、份数及实际文件路径。
- [ ] 用同一独立作业探查「载入图片」「定位面板」「打印机设定」「保存文件」和 RIP 结束状态。记录所属进程、可稳定识别的控件、单位、原点、旋转锚点、W/H 是否随旋转交换以及读写精度。测出驱动可用宽度、单页长度限制和进位步长。用参考 PRN 确认页宽为 570 mm、页长能随版高变化。
- [ ] **通过条件**　能把计划中的一份图绑定到正确对象并读回 X/Y、W/H 和角度，能在最终输出动作前读回设备和 `FILE`，能辨认本次 RIP 成功或失败。遇到自绘控件先试项目已有的 Win32 识别方式。关键字段仍无法可靠确认时，记录具体控件和人工步骤，保留作业供接管。

本机已核对 `D:\MainTop\DTP\dtpw.exe` 的文件版本为 `6.1.42.2506`，`DTPW.INI` 登记了 `HS 3200 DTF = hyaw4ac.prs`。随安装的 `D:\MainTop\DTP\dtpw.chm` 说明了定位面板和 `FILE` 端口。现有项目记录已验证 TIFF 在蒙泰的显示尺寸，独立白墨视图仍需另外的证据。[既有工作站记录](../../printflow/scrum-11134-maintop-reference-comparison-fixed-workstation.md) · [蒙泰手册第 3.6 节的 PRN 文件输出流程](https://support.udprinter.com/operation-manual/maintop_53_manual.pdf)

### 2. 绑定已审核输入并建立排版作业

- [ ] 在 `src/PrintFlow.Workflow/Prn/PrnJobService.cs` 建立草稿和作业快照。每项绑定 `ArtifactKey(SessionId, ApprovedPrintTiff, PrintOutputId)`、审核 ID、SHA-256、字节数、来源文件、实际物理宽高和份数。草稿可跨会话收图，同一审核版本的重复添加明确累加所需份数。
- [ ] 复用精确输出 ID 的审核判定和旧版 TIFF 的只读尺寸回退。旧记录缺少尺寸时，用已核对哈希的 TIFF 读取 `像素数 × 25.4 ÷ 对应方向 PPI`。排版查询与最终另存的选择令牌分开。添加时、取得作业输入时、发布前复核仍有效的审核版本。源文件复制到作业专用目录后核对字节数和哈希，蒙泰载入该副本。[审核解析](../../../src/PrintFlow.Workflow/Delivery/ApprovedArtifactResolver.cs) · [尺寸回退及文件校验](../../../src/PrintFlow.Workflow/Delivery/ApprovedArtifactDeliveryService.cs)
- [ ] 在 `src/PrintFlow.Infrastructure/Sqlite/Migrations/` 加入下一项迁移（当前下一号为 `0028`），由同项目 `Sqlite/SqlitePrnJobRepository.cs` 持久化作业、输入项、摆放结果与导出尝试。保留请求 ID、预设快照、状态、最终路径、长度和哈希。在同一事务内写入作业和成员。
- [ ] 在 `tests/PrintFlow.Tests/Integration/Persistence/PrnJobServiceTests.cs` 验证跨任务同名、同一设计的两个已审核尺寸、旧记录、待审/失效项、被替换的 TIFF、重复提交及启动后草稿恢复。放入待排清单后改变审核版本，预期指出受影响款项并停止导出。

### 3. 实现两种排版算法与独立几何校验

新增 `src/PrintFlow.Workflow/Prn/PrnLayoutPlanner.cs`。入口建议为 `OperationResult<PrnLayout> Plan(PrnLayoutRequest request)`。请求包含模式、版宽、间距、来源尺寸和份数。结果逐份记录来源 ID、份序、左上角 `X/Y`、占用 `W/H`、角度，以及整版宽高。求解和校验都可脱离蒙泰运行。

- [ ] **成品单排**　对 0° 和 90° 分别计算 `容量 = floor((版宽 + 间距) / (方向宽 + 间距))`。指定份数时先筛出能容纳该数量的方向。默认铺满时取版高较低的可行方向，再取容量较大的方向，同分优先 0°。第 `i` 份从 `X = i × (方向宽 + 间距)`、`Y = 0` 开始，`i` 从 0 计。
- [ ] **样品混排**　先生成逐行摆放的保底方案，再按面积、最长边、高度三种降序尝试。对每份的两个朝向，候选坐标取版面原点与已放矩形右边/底边加本作业间距的位置组合，允许小图放入大图侧边的空位。选择能令当前版高最低的位置，同分取靠上、靠左、旋转较少者。最终从完整可行方案中选总高度最低者。固定来源及份序打破并列，重复排同一单可得到相同结果。大清单在后台计算，合并重复候选位置并响应取消。
- [ ] **校验**　全部份数逐项对齐，`X,Y ≥ 0`，`X + W ≤ 570`（默认预设），`Y + H ≤ 版高`。任意两矩形须在水平或垂直方向至少相隔 10 mm。两种朝向均超宽时指出具体图和实测尺寸。内部用未按界面舍入的物理尺寸计算。保持图的原始尺寸。下发坐标按工位实测精度向留足间距的方向取整，复核页宽、间距及驱动单页长度上限。超出实测上限时列出所需版长，供操作员拆版。
- [ ] 在 `tests/PrintFlow.Tests/Unit/Workflow/PrnLayoutTests.cs` 固定下表的断言。对输入顺序、相同尺寸多份、恰好贴边、少 0.01 mm 的间距和超宽 0.01 mm 的摆放追加用例。几何校验须能单独拒绝人为构造的坏版。

| 验算用例（单位 mm） | 预期 |
|---|---|
| 样品 A 320×140、B 70×240、C 240×60，各一份 | 一组可行坐标为 A(0,0)、B(330,0) 转 90°、C(330,80)。宽 570、高 140，两处相邻间距都是 10。A 的最小可能高度就是 140，可用此例检验算法确实能利用空位。 |
| 透明边 A 280×120、B 280×80，相对的两边各有 20 透明 | 同排平放 A(0,0)、B(290,0)，整版 570×120。把 B 的 X 改成 260 或 289.99 都必须拒绝。 |
| 成品 135×90，铺满 / 指定 5 份 / 指定 6 份 | 铺满按高度优先，0° 放 4 份，高 90。指定 5 份时转 90°，一排宽 490、高 135。指定 6 份时提示最多 5 份。 |
| 单件 600×80 / 580×590 | 前者仅旋转后可放入，版高 600。后者两个方向均超宽，提示调整输入。 |

### 4. 驱动蒙泰摆放、读回并导出到文件

- [ ] 在 `src/PrintFlow.Workflow/Prn/IMaintopPrnExporter.cs` 定义 `ExportAsync(PrnExportRequest request, IWorkstationAutomationLease lease, CancellationToken cancellationToken)`，返回包含实际版面、设备、端口与暂存文件的 `OperationResult<PrnExportEvidence>` 异步结果。在 `src/PrintFlow.Infrastructure/Adapters/Maintop/MaintopPrnExporter.cs` 实现，并在应用组合入口注册。借用现有的工作站独占控制和目标窗口校验，控件定位依据任务 1 的实测结果。[工作站自动化租约](../../../src/PrintFlow.Workflow/Ports/IWorkstationAutomationLease.cs) · [控件身份校验](../../../src/PrintFlow.Infrastructure/Automation/Win32VerifiedControlSink.cs) · [应用注册入口](../../../src/PrintFlow.App/Composition/ServiceRegistration.cs)
- [ ] 针对本作业新建版面，设置宽度及计算所得高度，按份载入完整 TIFF。核对载入图像与画布都是原尺寸，透明边及四角标记完整。每份先旋转，再按旋转后的外框左上角定位。把实际来源与份序、角度、坐标、宽高、对象总数及页面尺寸读回，用任务 3 的校验器再验一遍。以任务 1 实测的字段精度解释显示值，结合原 TIFF 物理尺寸判断边缘。临界值无法证明满足 570/10 时，重新求可验证的位置或返回人工核对。
- [ ] 在标准打印设置中核对 `HS 3200 DTF`、文件端口 `FILE`、人工参照的生产预设、100% 输出比例、整版 1 份。保持方向标记、镜像层和 W1 对应关系。确认后向普通暂存目录输出唯一的 `.prn`。设备、端口、活动文档或对象身份不符时，在确认输出前停下。
- [ ] 在 `tests/PrintFlow.Tests/Unit/Automation/MaintopPrnExportTests.cs` 用替身验证错误端口、弹窗抢焦点、回读对象缺一份、坐标越界、RIP 报错及中途取消。断言错误场景触发的最终输出点击次数为零（已开始 RIP 的场景则核验成品发布次数为零）。

### 5. 发布成果、恢复中断并接入操作界面

- [ ] 暂存与正式目录位于同一卷，二者均为普通目录。等蒙泰显示本次 RIP 成功、文件可独占读且非空，先将本次尝试的目标路径、预期长度、SHA-256 和发布意图写入 SQLite，再以同卷原子移动发布并保留已有同名文件。校验正式文件后写入「PRN 已导出」。将源 TIFF 哈希及版面清单与结果一同记入 SQLite。现有 TIFF 交付代码可借鉴其文件校验与恢复做法，PRN 使用专属作业类型。
- [ ] 状态按「草稿 → 排版中 → 导出中 → PRN 已导出」推进。重复点击用同一请求 ID 返回原尝试。崩溃后先按本次尝试核对暂存文件和正式文件。已发布且身份与记录一致则恢复结果，完整暂存文件可继续发布，仍在写入或结果不明则进入「待核对」。文件名冲突、磁盘满或取消时保留原成果，重试分配新的尝试路径。
- [ ] 在 `src/PrintFlow.App/ViewModels/SessionViewModel.Completion.cs` 的已审核成品入口接入两个动作，用新 `PrnLayoutViewModel.cs` 承担跨任务清单及预览，更新 `Views/SessionScreenView.xaml` 与两种语言资源。在版面预览上显示外框、每款份数、方向和版高。确认一次即执行，完成后能从该作业重新打开成品目录。[完成页现有审核状态](../../../src/PrintFlow.App/ViewModels/SessionViewModel.Completion.cs) · [会话界面](../../../src/PrintFlow.App/Views/SessionScreenView.xaml)
- [ ] 在测试项目的 `Integration/Persistence/PrnJobRecoveryTests.cs` 和 `Integration/Ui/PrnJobUiTests.cs` 验证双击、租约被占用、发布前后两个崩溃窗口、同名成果、失败后重试，以及切换会话后仍能找回各自的样品或成品记录。

## 现有工作站怎样验收

| 次序 | 操作 | 通过证据 |
|---|---|---|
| ① 准备实测输入 | 在测试工作区按正常流程审核三组带标记的 CMYK + W1 TIFF。300 PPI 样品可取 A 3779×1653、B 826×2834、C 2834×708 像素。成品可取 1594×1063 像素。透明边组可取 3307×1417 和 3307×944 像素，相对边各留 236 像素透明。核对最终获批的 TIFF 仍含这些边。 | 每份均有审核 ID、哈希、像素/PPI、实际毫米数、应有的方向与白墨。纯算法表使用精确毫米，实机按获批文件换算。在 300 PPI 下，3307 px 为 279.9927 mm，3308 px 则为 280.0773 mm，两份后者平放加 10 mm 会超过 570 mm。 |
| ② 手工参照 | 按任务 1 为同一组输入、同一驱动预设制作参考 PRN，将输入和文件输出目录与热文件夹分开。 | 记录驱动版本或标识、`FILE`、原点、页面实际宽高、对象清单与坐标，保存手工 PRN 的路径、长度和哈希。 |
| ③ 自动排版演练 | 自动摆放样品三图和透明边两图，再依次生成成品默认行、指定 5 件行。先运行到版面读回，检查对象属性与四角标记。 | 样品有旋转、有侧边上下排放，三图实际高度接近 A 的 139.954 mm，以工位坐标精度核算。透明边在整幅矩形内，文件净距均满足 10 mm。成品依次为 4 件和 5 件、各一排，页宽及各件原尺寸正确。 |
| ④ 在蒙泰写出 PRN | 用已验证的文件配置运行完整链路。逐个核对正确目标、RIP 结束状态、暂存发布、重开成果位置。若工位有已确认可离线打开 PRN 的查看器，再与手工参照比较页幅、方向、图数及可见标记。 | 每个作业恰有一个可追溯的正式 PRN，作业记录的目的地为 `FILE`。若工位可查看只读队列日志，核对本次作业未进入设备队列。按来源、配置、几何和可读预览比较参照。哈希用于识别各文件，手工/自动 PRN 的二进制允许有作业时间等差异。若无离线解码能力，分别记录「版面及文件导出已验证」和「PRN 内容独立解读/白墨实物待人工验证」。本轮完成点是普通目录里的 PRN。 |
| ⑤ 故障与恢复 | 用替身验证设备端口异常，在测试工作区演练源 TIFF 变化、超宽、指定 6 件、同名文件、取消、重启。 | 来源错误和布局错误均在 RIP 前可见。正式目录只出现完整文件，原有成果哈希保持一致，每次有效请求只发布一次。重新启动后原 TIFF 审核与导出作业记录可查。 |

**留存记录**　每例附作业 ID、人工/自动标记、输入与预设快照、期望和蒙泰实际坐标、文件端口、RIP 完成状态、最终 PRN 路径/长度/哈希和验收结论。有差异时记录是布局计算、蒙泰回读、RIP 还是发布阶段出现的问题。版面预览和文件级验收只对其观察到的内容签收，实物打印另由操作员决定。

**实施后的回归命令**　在仓库根目录运行。第一条必须发现并通过新增 PRN 测试，第二条复核既有审核、保存与自动化边界，逐项与实施前基线比较。验收要求本功能零失败、已有功能零新增失败。

```powershell
$testProject = 'tests/PrintFlow.Tests/PrintFlow.Tests.csproj'
dotnet test $testProject --filter 'FullyQualifiedName~PrnLayoutTests|FullyQualifiedName~PrnJobServiceTests|FullyQualifiedName~MaintopPrnExportTests|FullyQualifiedName~PrnJobRecoveryTests|FullyQualifiedName~PrnJobUiTests'
dotnet test $testProject --filter 'FullyQualifiedName~ApprovedArtifactResolverTests|FullyQualifiedName~ApprovedArtifactDeliveryServiceTests|FullyQualifiedName~WorkstationAutomationLeaseTests|FullyQualifiedName~GuidedCompletionSaveTests|FullyQualifiedName~AutomationBoundaryTests'
```

**实施前回归基线（2026-11-30）**　在 `55563dd` 运行第二条筛选，81 项中 80 项通过、1 项失败。现有 `AutomationBoundaryTests.Production_source_contains_no_force_process_termination_API` 在 `.Kill(` 参数下命中已提交的 `WorkRuntimeStartup.cs` 第 40 行 `setup.Kill()`。这项失败列入后续对照。排版数字算例已独立验算，自动摆图、RIP 及参考 PRN 对照仍待实施后执行。[现有调用位置](../../../src/PrintFlow.Infrastructure/AiDesign/WorkRuntimeStartup.cs)

**交付顺序**　先在工作站证实 FILE 输出和数值读回，再完成审核绑定与两种算法。固定算例通过后接入蒙泰，最后完成文件恢复、操作界面和两种模式的实机对照。
