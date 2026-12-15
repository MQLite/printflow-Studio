# 印花圆角第一阶段验收记录

2026-12-15，固定工位，关联 [SCRUM-11319](https://yituoxx.atlassian.net/browse/SCRUM-11319) 及 SCRUM-11320 至 SCRUM-11325。只验收数字文件，未发送实体打印。局部框选和识别属于二期。

## 操作与边界

确认尺寸后，在白墨页选择「圆角处理」。首次建议为 10 mm、四角全选，可修改半径或单独选角。预览中可切换原图、圆角及移除区域，查看黑底、白底、棋盘格和四角。检查合并图层中的文字和装饰后确认，再独立选择 W1。终审可按四角放大，返回尺寸步骤调整后重新生成。

* 关闭或 0 mm 保持原流程。设置绑定审核版本和源文件 SHA-256，每次从该版本计算。旧记录无设置时关闭。同源改尺寸保留毫米值，重新核定可见范围。
* 坐标基于 300 PPI 最终网格。以 8 位 Alpha 大于零的像素确定整幅图案外接矩形，右边界和下边界不包含在内。半径按毫米乘 300 再除 25.4 计算。对投影到同一像素的标称尺寸允许毫米取整误差，实际圆弧始终限于短边一半。3307 × 2362 px 对应约 280 × 200 mm，可输入 100 mm。
* 仅边界像素需要 8 × 8 子像素采样。原 Alpha 乘以圆弧覆盖率，再按 W1 分支内缩。透明孔洞、外部留白和未选角保持原位。
* 启用后预览和两条路线共享 Magick.NET 缩放与蒙版。Photoshop 使用独立 8 位 PNG 工作副本，核验身份与几何，按原颜色配置执行 CMYK 转换和 W1 动作。圆角预览和 Photoshop 准备限制为单边 16384 px、6400 万像素，Photoshop 准备接受 RGB 或灰度。Magick.NET 保留原后端限制。无法应用时阻止输出。

## TIFF 工位对照

样件源文件 SHA-256 为 `B00E746FA617FFA0A562D12B47AF7E5F8669916F981507DE642936FE3FAF2A70`。带方向箭头、字形、异色色块、20 px 透明边、透明孔洞和半透明区域。样件小于 280 × 200 mm 上限，保持 660 × 480 px，300 PPI，55.88 × 40.64 mm。左上、右下 10 mm，半径约 118.11 px。大矩形、不同宽高比、单独的上下文字和缩放另有定向测试。

以下五元组为文件内 CMYK 与反相 W1 原始字节，坐标从左上角零起算。W1 覆盖值等于 255 减去第五字节。

| 位置 | 预期 | Magick.NET 实测 | Photoshop 实测 |
| --- | --- | --- | --- |
| 切除处 (25,25) 与孔洞 (330,240) | 各档均无墨 | 0,0,0,0,255 | 0,0,0,0,255 |
| 顶部切线 (140,20) | 仅 0 px 有白墨 | W1 原值 0 / 255 / 255 | 0 / 255 / 255 |
| 弧内侧 (55,55) | 白墨逐档减少 | W1 原值 0 / 4 / 255 | 0 / 4 / 255 |
| 右上未选角 (635,25) | 蓝色及满白墨 | 242,196,0,0,0 | 243,194,0,0,0 |
| 半透明区域 (330,26) | 约一半覆盖 | 110,32,127,18,128 | 110,32,127,18,128 |
| 内部 (420,180) | 红色及满白墨 | 55,247,229,36,0 | 55,245,227,36,0 |

回读逐像素检查。Magick.NET 还须与写入前五通道逐字节相同。Photoshop 允许合成和专色动作在非零覆盖边缘有 2 级舍入误差，CMYK 每通道不能超过覆盖上限，完全移除处无容差。工位跨后端采样容差为 3 级，实测最大差 2 级，W1 样点一致。结构检查拒绝缺失通道、错误分辨率和网格不匹配，像素反例分别保留了错误彩墨或白墨。

工位证据位于 `D:\PrintFlowStudio\QA\SCRUM-11325\tiff-20261214-234857-b27df821afe4407597b6a23f7d3f3edd\Sessions\QA\Working`。各分支的 `readback.json` 记录结构、路径、样点和哈希。

| 分支 | TIFF SHA-256 |
| --- | --- |
| Magick 0 | `B0592DD5F28D99417A660CBF9ED0FB99AE3358DE508A8FEE3C20E08A400FC7DA` |
| Magick 1 | `24F3AC16E91D51E76E5BDDC895F11A3CB4801509A928AB717375E1376627B9F6` |
| Magick 2 | `A4C243A29BA6B6ED9F618947D07CFB921F5F962B3B8941EEC1954425A8598894` |
| Photoshop 0 | `1B05136AC595E18C614345F3775C16344F7D19F7E993A54E8A2D864C350F6FF8` |
| Photoshop 1 | `D391FB0CE8664B8EE088CCCBCD1DB7C8C3B4C730E99A79416BC82EE9D650A9BA` |
| Photoshop 2 | `48D2B9B3379DB32172C174E3EE29CC4C2C44002C9BDAEAC24B7EA1AE88607064` |

## 蒙泰 FILE

以同哈希的 Magick 1 px TIFF 建立独立作业。已核对 HS 3200 DTF、V720x2400 8 Pass、W1 spot、100% 比例、镜像、旋转 90°，仅使用 FILE 路线。实际栅格 16157 × 5280，五平面，每平面每行 4040 字节。两次独立发布得到相同 SHA-256。最后一次的作业记录、路径、长度、暂存与正式文件哈希均匹配。

* 证据目录为 `D:\PrintFlowStudio\QA\SCRUM-11325\prn-20261214-235438-c2c7e0fc533a4e7eab38d7a67e349d01`，含 `history.json`、`samples.json` 和独立 QA 数据库。
* 正式文件为该目录中的 `Published\rounded.prn`，106656048 字节，SHA-256 为 `04D11AFD36B8BE64A841D1EC75F45B186ECD201D5782FE4EF1CD52D80F6EF84E`。
* 依据 TPF 读回位置 (264.68,55.88) mm 将源像素中心旋转后映射到 570 mm 镜像页面。每个点每个平面检查相邻 3 字节 × 5 行，表中为非零字节数。无墨点要求全部为零，实色点要求前四平面合计及白墨平面均大于零。

| 位置 | 源像素 | PRN 像素 | 五平面实测 |
| --- | --- | --- | --- |
| 左上切除 | 26,26 | 8591,5068 | 0,0,0,0,0 |
| 右下切除 | 633,453 | 7566,212 | 0,0,0,0,0 |
| 右上保留 | 633,26 | 8591,212 | 0,15,15,1,15 |
| 左下保留 | 26,453 | 7566,5068 | 0,2,0,15,15 |
| 弧内 | 85,85 | 8449,4596 | 2,5,15,15,15 |
| 孔洞 | 330,240 | 8077,2636 | 0,0,0,0,0 |

## 复测与失败记录

核心定向回归 168 项通过，含真实缩小后换选角、换 W1、旧成品哈希不变和四角终审返回确认。另完整复测白墨页和输出事务 27 项，全通过。两次共 193 个不同用例。可在 PowerShell 复跑。

```powershell
$cases = @(
    'GuidedProcessingPrintTests.Rounded', 'RoundedArtworkTests',
    'PhotoshopTiffWorkflowOutputTests.The_success_transaction_branches_on_no_adapter_identity',
    'ProductionTiffBackendTests.Artwork_corners', 'MaintopPrnExportTests',
    'PhotoshopTiffBoundaryTests', 'TiffReviewBoundaryTests', 'MagickProductionTiffProcessorTests',
    'ProductionTiffInspectorTests', 'FakePhotoshopStructuralFaultTests',
    'TiffFinalReviewModeTests.Artwork_corner', 'MaintopConnectionTests',
    'PrintPreparationPlanTests', 'ProductionTiffReviewDecoderTests'
)
$filter = ($cases | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
dotnet test tests/PrintFlow.Tests --filter $filter
dotnet test tests/PrintFlow.Tests --filter 'FullyQualifiedName~PhotoshopTiffWorkflowOutputTests|FullyQualifiedName~GuidedProcessingPrintTests'
```

* 工作流架构测试原先将下一段抠图重试方法纳入检查，也未包含提取出的版本创建方法。现分别检查成功事务与创建方法。白墨页测试调整为异步编辑完成后才绑定独立 STA 上的视图，避免跨线程修改集合。两项均已复测通过。
* Photoshop 曾拒绝 16 位临时 PNG。工作副本现明确编码为 8 位，原文件未改。工位焦点丢失及遗留保存窗口曾阻止运行，确认 QA 路径、取消测试副本另存为后复测通过。
* 蒙泰曾出现版本窗口和另一种「正在发送打印数据...」进度文本。保留弹窗检查，使用干净实例，兼容同一作业及页码的两种已知进度文本。早期仅暂存的输出不计入验收。首次成功发布后，证据写入因哈希值反序列化失败，现直接保留原始 RIP JSON 并核对正式文件。重新发布后测试通过。
* 工位用例均需显式开关。仅在固定工位空闲时分别设置 `PRINTFLOW_ROUNDED_PHOTOSHOP_SMOKE=1` 或 `PRINTFLOW_ROUNDED_MAINTOP_SMOKE=1`，使用 `dotnet test tests/PrintFlow.Tests --filter "FullyQualifiedName~RoundedArtworkWorkstationSmoke.Photoshop_and_Magick"` 或 `dotnet test tests/PrintFlow.Tests --filter "FullyQualifiedName~RoundedArtworkWorkstationSmoke.MainTop_FILE"`。未设置开关时的空跑不构成工位证据。
