# prn-maintop-20261221 · 计划与验收

PLAN_EXECUTE · v2.6 · Windows 本机 · master c8c602c 初始工作树干净，与 origin/master 一致。

1. 以同 PID、启动时刻一致但首读路径不同复现冷启动故障。仅在连续核实固定路径后绑定，拒绝真实替换并记录差异。
2. 回放 RIP 窗口。允许可验证的辅助窗口与进度共存，保留真实弹窗拦截、稳定返回和光栅校验。明确白墨设置和进程退出处理。
3. 沿用历史核验及恢复流程。区分已写出但无回执与可恢复的作业，禁止无凭据发布、重复提交或覆盖。
4. 定向执行连接、RIP、输出、SQLite 恢复及相关 UI 回归，独立评审并复查远端。不运行全量测试、不部署、不操作生产数据或真实打印机。第三方 dtpw.exe 内部崩溃只处理检测与恢复提示。

RouteOffset 0（默认），UNCHANGED。NormalRoute 与 RequestedRoute 相同。规划和状态机排查 gpt-6.2-sol max，规划后实现与回归 gpt-6.2-sol xhigh，CONTINUE。沿用已有恢复校验，无破坏性写入。ExecutionTarget 本地 Codex，主线程 MODEL_SWITCH_UNAVAILABLE，ActualRoute UNVERIFIED。独立评审 FRESH_REQUIRED，目标 gpt-6.2-sol xhigh，复查窗口归属和恢复门槛。以上用例通过、重要问题处理后交付，真机另验。
