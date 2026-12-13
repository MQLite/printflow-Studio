# 蒙泰与 HS 3200 DTF 的工作方式及开源替代范围

2026-12-14 · [SCRUM-11311](https://yituoxx.atlassian.net/browse/SCRUM-11311)

可以用开源组件实现 RIP 的排版、色彩转换和栅格处理，并保留 PrintExp 控制原机。当前缺少已在这台 HS 3200 的 PrintExp 上验证的开源设备文件编码器，也缺少替代流程的实物颜色和白墨验收。以 `720 × 2400 dpi / 8 Pass` 为首个目标，优先验证与蒙泰参考文件相同的 `fyft` 栅格输出。

## 固定工位的实际链路

1. PrintFlow 接收或生成审核后的 CMYK + W1 TIFF，按毫米排版。对照 TIFF 是 8 位、300 PPI，内嵌 Coated FOGRA39。W1 是独立专色，第五样本在本次对照 TIFF 中用 `0` 表示有白墨、`255` 表示无白墨。[固定工位文件验收](scrum-11295/README.md) · [同版面离线对照](scrum-11311-open-source-prn.md)
2. 本机蒙泰 6.1.42.2506 的 `DTPW.INI` 将 `HS 3200 DTF` 指向 `hyaw4ac.prs`。现有出口核对 `V720x2400 8 Pass`、介质 `V720x2400_DTF_8pass`、W1 专色、整版镜像、100% 和整版一份。驱动端口显示 `LPT1:`，实测走单独的「打印到文件」。蒙泰负责输出分色、介质色彩处理、网点和设备栅格。[固定工位文件验收](scrum-11295/README.md) · [蒙泰文件输出实现](../../src/PrintFlow.Infrastructure/PrnJobs/MaintopDocumentWindow.FileOutput.cs) · [蒙泰 V6 产品说明](https://www.maintop.com.cn/?detail=%E8%92%99%E6%B3%B0rip-v6-0)
3. 打印端由 PrintExp 读取设备作业，再由匹配的控制软件与主板执行。随设备提供的 `60英文版说明书.docx` 明确要求匹配 PrintExp 与主板程序版本。汉森原厂 RIIN 手册也说明，其 RIP 可以生成 PRN 再由控制软件读取。Epson 的 I3200 是喷头型号，是否能用某个 PRN 取决于控制软件、板卡、固件和设备模式。目标 PrintExp 在另一台电脑，本次核对止于本机文件。[汉森 RIIN 手册](https://en.hosonsoft.com/uploads/Driver/Help/help-Eng.pdf#page=21) · [汉森 PrintExp 手册](https://cncu.co.za/directTOFILM-DTF-Textile-Printer/Component%20Manuals/%E6%B1%89%E6%A3%AE%E6%89%93%E5%8D%B0%E8%BD%AF%E4%BB%B6%E8%AF%B4%E6%98%8E%E4%B9%A6.pdf) · [Epson I 系列](https://inkjet-solution.epson.com/products/i-series.html)

## 本地颜色曲线包

在 `D:\i3200\i3200` 中，能与安装驱动和生产预设对应的包是 `HS3200_DTF_4_6_8pass_20240909.rar`。用 RAR 解码器逐项读取，13 个文件与同名解包目录逐字节一致。RAR 的 SHA-256 为 `1e50fdc48cefce549d28162e2c0c698ce1c20f6263ff9d8b8f2446ad9df8766c`。

| 文件 | 验证结果 |
| --- | --- |
| `hyaw4ac.inf`、`hyaw4ac.prs`、`mtf7.pdv` | `.inf` 注册 **HS 3200 DTF**。包内与已安装的 `.prs` 都包含 `720 × 1200 / 4 Pass`、`720 × 1800 / 6 Pass`、`720 × 2400 / 8 Pass` 对应的介质名称。两份 `.prs` 哈希不同。包内 `mtf7.pdv` 与本机驱动目录副本哈希相同。 |
| `hyaw4ac.mcm`、`hyaw4acc.wpk`、`hyaw4acorigin.wpk` | `.mcm` 文件头是 `MtIcmV5`，已安装的 `D:\MainTop\DTP\hyaw4ac.mcm` 与包内副本相同，SHA-256 为 `b5aca0626bc1371a50b418ed78e8a0b1dcc22f53d71ba0ace274381cbe94a0a7`。两份 `.wpk` 有 `WPKF` 文件头，彩色包中可读到 `hyaw4ac.mcm` 引用。蒙泰官方将线性化、墨量、网点与墨滴组合纳入 MCM 校色。 |
| 五份 `V720x*.cma` | 均有 `Chroma SIXTHV7` 文件头。两份 2400 dpi 配置 `V720x2400_X.cma` 和 `V720x2400_ICC.cma` 都有对 `hyaw4ac.prs` 和 `tc35.icm` 的文本引用。还发现 JapanColor2001Coated、sRGB 等输入配置的文件路径。路径只能证明这些文件曾被引用，生产预设实际采用的 ICC、输入覆盖和渲染意图仍需在现场核实。 |
| `tc35.icm`、`tc35-1.icm` | 标准 ICC v4.3 输出设备 profile（`prtr`，CMYK，Lab PCS），有 `A2B0/1/2` 和 `B2A0/1/2` 查表。Pillow 的 LittleCMS 2.19 成功读取并把相同的四个 Lab 样本转换成两组不同的 CMYK 值。两份配置的输出查表哈希也不同。依据 2400 dpi 配置中的引用，`tc35.icm` 是首要对照候选。 |

标准 ICC 可用于候选流程的 CMYK 颜色转换。介质线性化、墨量限制、网点和墨滴档位要在相同墨水、膜材和模式上分别验证，W1 作为独立白墨平面处理。若更换半色调或出墨条件，应实测旧 ICC 的效果并视结果重新线性化和测色。输入端使用 TIFF 内嵌 ICC 或明确的源配置，并依据现场设置判断 CMYK 是否需要转换、是否保留纯黑。[蒙泰 MTCOLOR](https://www.maintop.com.cn/?detail=%E8%92%99%E6%B3%B0%E8%89%B2%E5%BD%A9%E7%AE%A1%E7%90%86%E7%B3%BB%E7%BB%9F) · [ICC v4 规范](https://www.color.org/icc-1_specification/) · [LittleCMS](https://github.com/mm2/Little-CMS) · [ArgyllCMS 打印机校色流程](https://www.argyllcms.com/doc/Scenarios.html#PP1)

同目录的 `RIIN-3200.rar` 另含 `QC_UV-I3200-DTF-7.1.37.7.dpf` 和 RIIN 安装程序。汉森手册将 DPF 定义为 RIIN 打印机导入包，包含板卡驱动、曲线和软件驱动。该 DPF 只核对了目录项，现场适配仍待验证。[汉森 RIIN 手册](https://en.hosonsoft.com/uploads/Driver/Help/help-Eng.pdf#page=49)

## 可复核的设备文件差异

重新运行了本机 QA 的 `SCRUM-11311\verify-compare.py`。参考 TIFF 和三份输出均已复读。蒙泰与 MSY 的文件头、长度和 6 个白墨探针通过既有断言，Digonto 的 Epson 命令流首尾通过断言。[样件身份、坐标、上游版本和许可](scrum-11311-open-source-prn.md)

| 输出 | 本机文件所见 |
| --- | --- |
| 蒙泰 `external-two.prn` | `fyft`、48 字节头、720 × 2400 dpi、16157 × 8504 点、逐行交错 5 个墨面，每面每点 2 位、每行每面 4040 字节、总计 171780848 字节。两处有墨环有白墨，空心和透明边无墨。整文件统计中，第五墨面实际出现四种 2 位值，四个彩墨平面在这张参考图中只出现 0 和 1。仍需纯色色条确定前四面的确切墨序，以及用灰阶参考验证墨滴档位。 |
| MSY Rip 1.10.0 | 8 Pass 模式写出 `0x5555` PRT，按 8 个数据块组织。相同探针中有墨环无白，空心和透明边满白。保留 TIFF W1 和修正极性都要做，文件仍需独立验证。 |
| Digonto DTFRIP 1.10.6 | 写入 Epson L800 的 ESC/P2 命令流，缺少该 HS 预设。同一输入的三个分色探针均为满白。 |
| Gutenprint 5.3.5 | 上游型号表未列出 HS 3200、I3200 或 Hoson 对应设备驱动。[Gutenprint 型号表](https://gimp-print.sourceforge.io/p_Supported_Printers.php) |

现有候选适合参考排版、分色和半色调代码。公开商用 RIP 已有通过 Windows PrintExp 输出的产品，可佐证替换 RIP 这一架构可行，具体板卡和设备模式仍要逐台查验。[UPrint 的 PrintExp 输出说明](https://uprintsoftware.com/)

## 建议的验证顺序

1. **先定 PrintExp 文件接口。** 记录现场 PrintExp 版本、板卡配置和固件信息。用既有 `PrintExp-preview.zip`，先预览蒙泰参考，再预览两个候选。记录识别、显示尺寸、DPI、Pass 和墨层，预览阶段与实体打印分开验收。
2. **离线复现一个 8 Pass 设备文件。** 优先找厂家格式说明或 SDK。若无可用接口，先用读取到的蒙泰参考栅格做本地编码往返，校验文件头、行对齐、位序、各墨面、镜像和版面大小。再用独立的 C/M/Y/K/W1 色条、白墨渐变和透明空心图确认墨序、极性及各档覆盖。
3. **最后比较实际成品。** 沿用同一打印工位、8 Pass、膜、墨和转印条件，对照重复输出的蒙泰样件，检查颜色、灰阶、彩白套准、白墨边、细线和空心。只在文件与成品两项均验收后启用开源生产导出。[当前生产选项](../../src/PrintFlow.Workflow/PrnJobs/PrnExportOptions.cs)
