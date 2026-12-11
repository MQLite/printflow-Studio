# HS 3200 DTF 开源 PRN 引擎兼容性验证 · SCRUM-11311

**2026-12-12 文件验证结论：暂停 SCRUM-11312 的开源引擎集成。** 两个可在 Windows 上写设备文件的候选均已离线出样。MSY 的白墨在空心和透明边上与蒙泰相反。Digonto 输出 Epson 命令流，且透明边被分成满白。生产导出继续使用已验收的蒙泰预设。目标工位 PrintExp 的文件识别另列为待验。

## 同版面离线实测

对照采用 SCRUM-11310 已确认作业 `a3e52179-9cc3-4ed2-936f-d10a354516d1`。输入为单页 `w1-standard.tif`，1594 × 1063 px、300 PPI、CMYK + W1，SHA-256 为 `18cb5eeb4f8142196860c750a28ce895b2128ad73598cc03b3ab4514b5332827`。版面为 570 × 90.0007 mm，两份均为 0°，左上角分别在 (145.041, 0) 和 (290, 0) mm。蒙泰记录的设置为 HS 3200 DTF、V720x2400 8 Pass、100%、整版镜像、W1 spot。

| 本地文件 | 文件头与栅格 | 实测字节数 | SHA-256 |
|---|---|---:|---|
| 蒙泰 `external-two.prn` | `fyft`。16157 列 × 8504 行，每行依次写五个平面，各 4040 字节。 | 171780848 | `370fe878c0361d6206bd3dbc652511724f03d3fdbf5fee0473216a08696bc2b5` |
| MSY `layout-300ppi.prt` | `55 55 00 00`。头内分辨率 720 × 2400，8504 行，八个连续数据块，每行 2024 个 16 位字，共 4048 字节。 | 275393584 | `bce83a1f1c035f6f7ae7b5731c0fe6b31ec323107a8b334aca6f3bc8d44f5d3a` |
| Digonto `digonto-l800.prn` | EJL 1284.4 / Epson ESC/P2。其 draft 模式为 720 × 720，彩、白各 1 Pass。已核对起始包及作业结束命令。 | 685598 | `d783f2c18cb20f8ce44a9d44555f8269f76df15060bf21f2031192cd2722630b` |

蒙泰与 MSY 的总长度均等于各自的 48 字节头加全部栅格行。MSY 按源代码的块内排列读取 C、M、Y、K 和白墨槽位，不能用蒙泰的五平面行偏移解释。Digonto 在 L800 的喷头槽位输出带颜色码的命令。本次只启用一个白墨槽。其 720 × 720 设置用于量化差异，上游没有对应的 HS 预设。

| 输入像素位置（原图左上为原点） | TIFF 第五样本 | 蒙泰镜像位置的 W1，15 字节内非零数 | MSY 镜像位置的白墨字 | Digonto 镜像分色值（编码前） |
|---|---:|---:|---:|---:|
| 有墨环 (363, 531) | 0 | 15 | 0 | 255 |
| 环内空心 (398, 531) | 255 | 0 | 65535 | 255 |
| 透明边 (4, 4) | 255 | 0 | 65535 | 255 |

蒙泰及 MSY 在两份图的六处文件探针给出相同规律。蒙泰有墨环的前四面各有 2、15、7、9 个非零字节，空心与透明边全部为零。MSY 把第五样本按 alpha 阈值处理，此版白墨覆盖率达 99.3%。Digonto 的三个值取自第一份图的整版镜像分色数组，最终 ESC/P2 字节流另做首尾检查。两者都没有复现蒙泰的 W1。

### 工位复核

原始记录与生成脚本保存在普通 QA 目录 `D:\PrintFlowStudio\QA\SCRUM-11311`。在该目录可用 `venv\Scripts\python.exe run-compare.py msy` 或 `venv\Scripts\python.exe run-compare.py digonto` 重新生成样件。将当前进程的 `PYTHONPATH` 指向本目录下的 `digonto-1.10.6` 后，以同一解释器运行 `verify-compare.py` 可重算哈希、长度及二进制探针。实测环境为 Python 3.14.7、NumPy 2.5.4、Pillow 13.0.0、tifffile 2026.11.26。

MSY 的入口一次接收一份 TIFF。工位脚本按 300 PPI 取最近像素，将原图两份排入 6732 × 1063 px 单页，复制全部五个样本和 Photoshop 资源，空白处按输入约定设置为零 CMYK、第五样本 255，写后逐像素核对。此版面 TIFF 的 SHA-256 为 `fe3f15fd361b6b172de481c8bdd6cb55721933a4c2290d203abb821ad3b238eb`。运行上游 Python 源码的 8 Pass 预设，关闭 ICC 转换，白墨收缩取零，未加载随包的 SAi DLL。Digonto 直接接收原 TIFF 和作业中的毫米坐标，使用其 `separate` 和 `rip_separation` 文件输出入口。

### PrintExp 识别与验收状态

操作员确认，实际使用的 PrintExp 在另一台打印电脑上，目前无法预览。尚无目标控制软件的识别结果。QA 目录中的 `PrintExp-preview.zip` 包含蒙泰参考、MSY PRT 和 Digonto PRN 三个文件，解压读回复算的 SHA-256 与上表逐一一致。工位可先打开参考文件确认预览入口，再打开两个候选，记录 PrintExp 版本、是否识别、显示尺寸及提示。即使软件能预览，表中的白墨差异仍须解决后才能进入生产集成。

本次运行 Release 过滤用例 `MaintopPrnExportTests.Only_the_verified_file_route_and_complete_job_raster_return_staging_evidence`，18/18 通过。测试覆盖现有蒙泰文件导出检查；候选实测来自上述两个独立写入器及其输出文件。

## 候选引擎与设备支持

目标是复现蒙泰的 HS 3200 DTF 作业，要求 720 × 2400 dpi、8 Pass、整版镜像，并保留输入 TIFF 的 CMYK 与 W1。下表分别列出候选版本、可复核的输出路径和许可依据。设备名称、文件扩展名和分辨率相同，均不足以确认栅格排列或墨路映射。

| 项目与版本 | Windows 与文件输出 | 对此工位的适用范围 |
|---|---|---|
| MSY Rip 1.10.0，`b89b507` | 上游提供 Windows 10/11 x64 安装程序，Python 的 `core.pipeline.rip_isle` 可将 TIFF 写为 PRT。项目声明 MIT，随附的 SAi Flexi 网点 DLL 及其依赖缺少独立的再分发依据。 | 最接近目标的预设是 `JLHS600EPS3200 (DTF 8PASS)`，标称 720 × 2400。上游报告的实机范围为 Audley Malina、6 Pass、纵向 1800 dpi。8 Pass 预设的存在只支持离线比对。[版本与支持范围](https://github.com/msykim29/msy-rip/tree/b89b507e50a75cfc61337b17b549566a3683ecfa) · [预设](https://github.com/msykim29/msy-rip/blob/b89b507e50a75cfc61337b17b549566a3683ecfa/core/machines.py) · [MIT](https://github.com/msykim29/msy-rip/blob/b89b507e50a75cfc61337b17b549566a3683ecfa/LICENSE) · [第三方 DLL 调用](https://github.com/msykim29/msy-rip/blob/b89b507e50a75cfc61337b17b549566a3683ecfa/core/dither_native.py) |
| Digonto DTFRIP 1.10.6，`b390da3` | 提供 Windows x64 安装程序。源码 CLI 的 `print --output <文件>` 分支仅写本地 PRN。按项目说明适用 AGPL-3.0-or-later，设备 ICC 需另行提供。 | 写文件分支调用 Epson L800 的 ESC/P2 编码器。质量预设覆盖 1、2、4、6 Pass，缺少 720 × 2400 / 8 Pass。图片转为 RGBA，白墨基于透明度计算，此路径不能保留原始 W1 分色。[版本与许可](https://github.com/digontodev/digonto-dtfrip/tree/b390da3fad8132ea68302624af6f8e446aadb05f) · [CLI](https://github.com/digontodev/digonto-dtfrip/blob/b390da3fad8132ea68302624af6f8e446aadb05f/dtfrip/cli.py) · [设备模式](https://github.com/digontodev/digonto-dtfrip/blob/b390da3fad8132ea68302624af6f8e446aadb05f/dtfrip/modes.py) · [分色与编码入口](https://github.com/digontodev/digonto-dtfrip/blob/b390da3fad8132ea68302624af6f8e446aadb05f/dtfrip/rip.py) |
| Gutenprint 5.3.5 | 面向 CUPS/Linux/Unix 的设备驱动库，可链接 libgutenprint。此版上游仅发行源码。项目使用 GPL-2.0-or-later。 | 在 5.3.5 的官方型号表中检索 `HS 3200`、`Hoson`、`BYHX` 均无匹配，未找到可选的目标编码器或该机型的 Windows 文件输出驱动。[发行说明](https://sourceforge.net/projects/gimp-print/files/gutenprint-5.3/5.3.5/) · [型号表](https://gimp-print.sourceforge.io/p_Supported_Printers.php) · [库接口](https://gimp-print.sourceforge.io/reference-html/c47.html) · [许可说明](https://sourceforge.net/p/gimp-print/news/2008/01/gutenprint-502-release/) |
| Keditec K2 DTF RIP，源码 `c8b9023` | 提供 Python CLI，将 TIFF 直接写入本地 PRN。仓库未列出 Windows 安装包或再分发许可。 | 编码器固定使用 `0x5555` 文件头、720 × 1800 dpi 和 K/C/M/Y/W 行交错排列。白墨按图像内容重新生成。可用于研究另一种五色设备文件，缺少目标工位预设。[项目与文件清单](https://github.com/kLaz3r/dtf-prn-reverse-engineering/tree/c8b90237c739262a785ef06005853c38b69fe966) · [写入器](https://github.com/kLaz3r/dtf-prn-reverse-engineering/blob/c8b90237c739262a785ef06005853c38b69fe966/tools/rip.py) |

MSY 的实际 TIFF 转换入口把第五样本当作 alpha，以 128 为阈值生成白墨，并对每个墨层做水平翻转。写入器固定输出 48 字节小端头，首字为 `0x00005555`，第八个 32 位字为 8，随后写八个数据面。它与同仓库可传任意通道数的底层 `prt.yaz` 是两个入口。评估应以 TIFF 转换入口的成品对照蒙泰文件，特别要核实 W1 极性和实际排版边界。[TIFF 转换与写入路径](https://github.com/msykim29/msy-rip/blob/b89b507e50a75cfc61337b17b549566a3683ecfa/core/pipeline.py) · [底层 PRT 读写器](https://github.com/msykim29/msy-rip/blob/b89b507e50a75cfc61337b17b549566a3683ecfa/core/prt.py)

商用对照 Sapiens CoreFlow RIP 26 的厂商规格覆盖 Windows x64、HOSON/BYHX 原生 PRN、720 × 2400 和 8 Pass，采用按工位永久授权。本次查到的资料未授予 PrintFlow 内嵌再分发权。另一个直接涉及汉森的公开项目 `dounix/hoson` 记录了如何运行现成的 PrintExp，其文件树未提供 TIFF 到设备 PRN 的编码器。[Sapiens 厂商规格和许可](https://deltaecoreflowrip.com/en/dtf-rip-software/) · [dounix/hoson 源码树](https://github.com/dounix/hoson/tree/73124caa682d391b26bd804a04d667a031db1fb3)
