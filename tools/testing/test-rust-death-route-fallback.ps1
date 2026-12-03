#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$CheckpointArchivePath,
    [Parameter(Mandatory)][string]$CheckpointSelector,
    [Parameter(Mandatory)][string]$CombatSolverBuildDir,
    [Parameter(Mandatory)][string]$Sts2GameRoot,
    [Parameter(Mandatory)][string]$RitsuWorkshopRoot,
    [Parameter(Mandatory)][string]$EvidenceDirectory,
    [ValidateRange(1, 600)][int]$BudgetSeconds = 60
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$instance = 'rust-death-fallback-' + [Guid]::NewGuid().ToString('N')
if ($env:COMBATSOLVER_HEADLESS_ROOT) {
    throw '此验证使用仓库默认的独立测试实例目录。'
}
$profile = Join-Path $repository ".local/headless-instances/$instance/Roaming/SlayTheSpire2"
New-Item -ItemType Directory -Path $profile -Force | Out-Null
@{
    performanceMigrationVersion = 249
    useRustCombatKernel = $true
    onlineStatisticsEnabled = $false
    maxCombatSolveSeconds = $BudgetSeconds
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $profile 'combat_solver_settings.json') -Encoding utf8NoBOM

# 回放包及真实运行状态从本地传入，验证只生成独立实例中的测试报告。
& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'run-unattended-test.ps1') `
    -ScenarioId 'RUST-DEATH-ROUTE-FALLBACK' -HeadlessInstance $instance `
    -CheckpointArchivePath $CheckpointArchivePath -CheckpointSelector $CheckpointSelector `
    -CombatSolverBuildDir $CombatSolverBuildDir -Sts2GameRoot $Sts2GameRoot `
    -RitsuWorkshopRoot $RitsuWorkshopRoot -EvidenceDirectory $EvidenceDirectory `
    -ReplayMode SearchOnly -ExpectedInitialOnlyDeathRoutesFound 0 -ExpectedInitialFinalEnemyHpAtMost 0 `
    -TimeoutSeconds (2 * $BudgetSeconds + 55) -ExitOnComplete -CleanupInstanceOnExit
if ($LASTEXITCODE -ne 0) {
    throw "搜索回放未通过，退出码 $LASTEXITCODE。"
}

$route = Get-Content -Raw -LiteralPath (Join-Path $EvidenceDirectory 'search-result.json') | ConvertFrom-Json
$events = Get-Content -Raw -LiteralPath (Join-Path $EvidenceDirectory 'runtime-events.json') | ConvertFrom-Json
$fallback = @($events | Where-Object { $_.message -match 'RUST_KERNEL_INCOMBAT_FALLBACK .*code=rust_kernel_death_only' })
if ($fallback.Count -ne 1 -or !$route.snapshot.allEnemiesDead -or $route.snapshot.playerDead) {
    throw '应先核验 Rust 死亡路线并回退一次，再由 C# 返回胜利路线。'
}
"Rust 死亡路线回退验证通过，终局剩余 $($route.snapshot.playerHp) HP。"
