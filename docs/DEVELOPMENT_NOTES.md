# CombatSolver 开发笔记

这里只记录当前未发布的行为变化。发布定稿后将该批次完整移入历史卷。

## 战斗结算对拍修复

- 盛碗虫（石）的头槌在瓦皮代挡后仍按玩家处的格挡结果判定失衡。玩家已有格挡且未受到剩余伤害时，瓦皮完全接下攻击也会触发击晕。
- 先计算原攻击的格挡和伤害，再执行荆棘等伤前回调，最后应用事先计算的结果。荆棘击杀带有爆炸的敌人时，爆炸和原攻击各自按原版顺序结算。
- 残杀千足虫的最后一个节段死亡时，同步清除已永久死亡节段的存活标志，使求解器及时判胜。
- 智能用药在回合内从现有多样性配额中为迅捷药水的抽牌与紧接着兑现收益的出牌保留少量候选。束宽、节点预算和终局药水成本保持原样。
- 离线回放可保留原版选牌暂停，用于对拍熵和十字弓等依赖时序的组合。

1.0.5 的偷窃遭遇保牌保钱修复与 C# `HotKernel` 16 项语义对拍收口见[历史卷 38](archive/development/volume-38.md)，玩家说明见[1.0.5 更新日志](releases/1.0.5-RELEASE_NOTES.md)。

1.0.4 的原生 Rust 并行战斗内核集成（PR #278）、审计加固、直播 API 与离线批测升级见[历史卷 37](archive/development/volume-37.md)，玩家说明见[1.0.4 更新日志](releases/1.0.4-RELEASE_NOTES.md)。

1.0.3 的 STS2 v0.114.0 全量适配、发布安全加固与 30s/600s 求解时长调整见[历史卷 36](archive/development/volume-36.md)，玩家说明见[1.0.3 更新日志](releases/1.0.3-RELEASE_NOTES.md)。

1.0.2 的搜索策略调优、死循环消除与高风险战斗重算清零见[历史卷 35](archive/development/volume-35.md)，玩家说明见[1.0.2 更新日志](releases/1.0.2-RELEASE_NOTES.md)。

1.0.1 的遗物计数／局外成长全链路恢复与高风险重算清零见[历史卷 34](archive/development/volume-34.md)，玩家说明见[1.0.1 更新日志](releases/1.0.1-RELEASE_NOTES.md)。

1.0.0 的 HotKernel v2 新一代高速引擎、药水省血阈值与 0.113.1 全量适配见[历史卷 33](archive/development/volume-33.md)，玩家说明见[1.0.0 更新日志](releases/1.0.0-RELEASE_NOTES.md)。

0.50.1 本地定稿的智能药水修复及 PR #213、#224、#226 见[历史卷22](archive/development/volume-22.md)，玩家说明见[0.50.1 更新日志](releases/0.50.1-RELEASE_NOTES.md)。外部发布状态以对应标签及发布记录为准。

0.50.0 的 PR #207、PR #211、智能药水与组合补搜定稿及性能研究见[历史卷20](archive/development/volume-20.md)。其他记录见[归档索引](archive/development/README.md)。

0.51.0 的标准模式适配、请求预算显示和路线优化见[历史卷 23](archive/development/volume-23.md)，玩家说明见[0.51.0 更新日志](releases/0.51.0-RELEASE_NOTES.md)。

0.51.1 的恐惧／极速模式适配与实例状态修复见[历史卷 24](archive/development/volume-24.md)，玩家说明见[0.51.1 更新日志](releases/0.51.1-RELEASE_NOTES.md)。

0.51.2 的属性削减、诅咒持续时间和仪式兽修复见[历史卷 25](archive/development/volume-25.md)，玩家说明见[0.51.2 更新日志](releases/0.51.2-RELEASE_NOTES.md)。

0.51.3 的同牌多减益与部署异常修复见[历史卷 26](archive/development/volume-26.md)，玩家说明见[0.51.3 更新日志](releases/0.51.3-RELEASE_NOTES.md)。

0.51.4 的战斗逻辑与选牌续接修复见[历史卷 27](archive/development/volume-27.md)，玩家说明见[0.51.4 更新日志](releases/0.51.4-RELEASE_NOTES.md)。

0.51.5 的结算顺序与运行时交接修复见[历史卷 28](archive/development/volume-28.md)，玩家说明见[0.51.5 更新日志](releases/0.51.5-RELEASE_NOTES.md)。

0.51.6 的社区 PR 整合与日志上传修复见[历史卷 29](archive/development/volume-29.md)，玩家说明见[0.51.6 更新日志](releases/0.51.6-RELEASE_NOTES.md)。

0.51.7 的薄荷尖塔兼容与诊断取证修复见[历史卷 30](archive/development/volume-30.md)，玩家说明见[0.51.7 更新日志](releases/0.51.7-RELEASE_NOTES.md)。

0.51.8 的治疗补丁启动修复见[历史卷 31](archive/development/volume-31.md)，玩家说明见[0.51.8 更新日志](releases/0.51.8-RELEASE_NOTES.md)。

0.51.9 的愚者能力牌路线优化见[历史卷 32](archive/development/volume-32.md)，玩家说明见[0.51.9 更新日志](releases/0.51.9-RELEASE_NOTES.md)。
