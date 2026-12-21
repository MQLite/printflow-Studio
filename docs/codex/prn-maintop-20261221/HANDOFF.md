# prn-maintop-20261221 · 本机验证记录

Windows · development-routing v2.6 · printflow-Studio · master · 基线 c8c602c · 范围及路由见 PLAN.md。

## 改动

- Win32ExternalAppWindowLocator 统一读取绝对路径。MaintopDocumentWindow.Connection 限定在刚启动的实例核实路径，记录 launchPath、pathRecheck 和 identityMismatch。已有实例、换 PID 或启动时刻变化不能使用该例外。
- MaintopDocumentWindow.Rip 在 FILE 阶段记录同进程、主窗口直接拥有的无标题 OGL 窗口。进度绑定后，只有这个后台窗口可与已验证的进度共存。它不能提供完成证据。原始文档返回、进度窗口销毁、光栅与文件身份校验仍然生效。
- MaintopDocumentWindow.Focus 和 FileOutput 区分驱动设置子窗口与辅助窗口。遇到歧义时停止，不猜测操作对象。进程退出后按提交阶段提示处理。
- MaintopPrnExporter 与 PrnPublicationService.Inspection 引导核验已有文件。已存在的直接输出缺少 rip.json 时仍禁止自动恢复或重新生成。未改动历史作业、数据库架构或安装目录。

## 证据

1. 原代码的定向回归 80 例中 4 例失败，覆盖临时路径、身份诊断、白墨弹窗提示和缺少回执的输出提示。
2. 用构建后的 Release 组件、模拟定位器及两组历史窗口标识离线回放。正常路径和启动路径不一致后稳定两种情形均可连接，打印进度和已绑定的辅助窗口可共存。原日志未保存首读路径，无法还原它的具体值。
3. 独立只读评审使用无历史继承的子代理，路由偏移 0，运行模型及档位 UNVERIFIED。修复设置窗口前台快捷路径绕过检查、已记录窗口失去 owner 后被忽略两项问题。补充决策测试，复审通过。
4. 扩展检查中 WorkstationVerificationBoundaryTests 的脚本关键字扫描有三项既有失败。PowerShell、powershell 命中 WorkRuntimeStartup.cs 第 25 行，RunCommand 命中 SessionViewModel.ImageProcessing.cs 第 101、261 行。两份源文件和检查本身与 c8c602c 一致，未修改这些模块或放宽断言。

5. Debug 扩展检查 188 项，通过 185 项，失败仅上述三项。复审后 Release 定向回归 155 项全部通过，0 跳过。覆盖蒙泰连接、RIP、文件导出、作业恢复、相关 UI 和启动入口边界。未运行全量测试。

## 复测

在仓库根目录执行以下定向命令。TRX 留在本地 artifacts/prn-maintop-20261221。

```powershell
dotnet test tests/PrintFlow.Tests/PrintFlow.Tests.csproj --no-restore -c Release --filter "FullyQualifiedName~MaintopConnectionTests|FullyQualifiedName~MaintopRipTransitionTests|FullyQualifiedName~PrnJobRecoveryTests|FullyQualifiedName~MaintopPrnExportTests|FullyQualifiedName~ExternalPrnUiTests|FullyQualifiedName~PrnJobUiTests|FullyQualifiedName~WorkstationVerificationBoundaryTests.Only_the_guarded_launch_site_may_start_a_process" -v minimal --logger "trx;LogFileName=final-prn.trx" --results-directory artifacts/prn-maintop-20261221
```

## 真机验收边界

部署需单独授权。部署后在隔离工位使用测试 TIFF 和全新目标路径，分别检查冷启动与复用实例、白墨弹窗、RIP 进度及返回、已有目标拒绝重复输出。验证只输出到文件且最终只有一份符合排版的 PRN。若 dtpw.exe 再次在创建文档时崩溃，保留 Windows 事件和转储供驱动厂商定位。未声称已修复第三方二进制内部的访问冲突。