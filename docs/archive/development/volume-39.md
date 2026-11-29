# 开发历史卷 39

## 1.0.6 Var0 精度导入修复、Wither 回合末扣血对齐与 12 张动态计算牌差值去重

- **整数 `Var0` 小数精度匹配修复（`HotRootBuilder`）**：
  - 将整数 `Var0` 差值导入时的 `DecimalScaleMatches` 比较基准由 `expected` 修正为 `expected + (short)whole`，使常规整数改值牌继续复用 `CanonicalDefId` 并通过 `Var0Delta` 表达偏移，同时仍对不同小数精度（如 `12.0m` vs `12m`）分配独立变体定义。
- **`Wither` 回合末自伤对齐（`HotCombatEngine.Turn`）**：
  - 回合末 `HotCustomCardId.Wither` 扣血由硬编码 `3 + c.Var0Delta` 改为 `def.GetDamage(c.UpgradeLevel, c.Var0Delta)`，保证规范定义与变体定义在 `Aeonglass` 连续伪升级中均与原版一致。
- **12 张动态计算牌差值去重（`HotRegentNecro` / `HotFoolTarot`）**：
  - `GetVarInt` 已内置 `Var0Delta`／`Var1Delta` 应用，移除 `CrescentSpear`、`Supermassive`、`DeathMarch`、`Protector`、`SoulStorm`、`Squeeze`、`TimesUp`、`Unleash`、`Anguish`、`HarmonicShield`、`WahSymphony`、`TheTower` 中重复叠加的 `card.Var0Delta`／`card.Var1Delta`。
- **实机 `sts2.dll` 导入回归门禁（`OfflineSearchHarness --verify-hot-import`）**：
  - 新增 `HotImportRegressionChecks.cs`，提供 5 项基于实机 `sts2.dll` 的回归校验（规范 `Wither` 导入与回合末扣血、变体精度隔离、后续伪升级递增至 15、`Aeonglass` T11/T12 固定动作血量与格挡、以及 `CrescentSpear` 动态计算 `Var0Delta` 去重）。
- 保持 `rust/` 零改动，沿用预构建 `sts2_combat_rs.dll`。

测试证据见[测试卷 39](../testing/volume-39.md)。
