#requires -Version 7.4
# No game is launched. Host capacity and the game-name census are controlled
# fixtures; launcher identity validation still uses the real pwsh process.
param([switch]$ProfileOnly, [switch]$RitsuOnly)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'headless-runtime.ps1')

function Assert-LauncherNotCancelled { }
function Get-HeadlessHostCapacity { return @{ cpu = 8; totalMiB = 32768; availableMiB = 24576 } }
function Get-Process {
    [CmdletBinding()]
    param([string]$Name, [int]$Id)
    if ($PSBoundParameters.ContainsKey('Name')) {
        if ($script:UnknownGame) { return [pscustomobject]@{ Id = 987654 } }
        return
    }
    return Microsoft.PowerShell.Management\Get-Process -Id $Id -ErrorAction SilentlyContinue
}
function Assert-HostFixture([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "Headless infrastructure assertion failed: $Message" }
}
function Assert-AdmissionRejected([hashtable]$Context) {
    $rejected = $false
    try { Enter-HeadlessHostLease $Context $null } catch {
        if ($_.Exception.Message -notlike 'Headless host admission timed out*') { throw }
        $rejected = $true
    } finally { Exit-HeadlessHostLease $Context }
    Assert-HostFixture $rejected 'expected bounded admission timeout'
    Assert-HostFixture (-not (Test-Path -LiteralPath $Context.LeasePath)) 'failed request left a queued lease'
}

if ($RitsuOnly) {
    $fixture = Join-Path ([IO.Path]::GetTempPath()) ('combatsolver-ritsu-test-' + [Guid]::NewGuid().ToString('N') + '.json')
    @{ schema = 2; variants = @('0.9.0', '0.107.1', '0.113.0', '0.111.0', '0.10.0') |
        ForEach-Object { @{ compatTarget = $_ } } } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $fixture
    foreach ($case in @(
        @('0.113.0', '0.113.0'), @('0.113.1', '0.113.0'), @('0.114.0', '0.113.0'),
        @('0.111.9', '0.111.0'), @('0.10.1', '0.10.0')
    )) {
        Assert-HostFixture ((Get-HeadlessRitsuCompatibilityTarget $fixture $case[0]) -eq $case[1]) "wrong compatibility target for $($case[0])"
    }
    $rejected = $false
    try { Get-HeadlessRitsuCompatibilityTarget $fixture '0.8.0' | Out-Null } catch {
        if ($_.Exception.Message -notlike 'This RitsuLib bundle does not support*') { throw }
        $rejected = $true
    }
    Assert-HostFixture $rejected 'future-only variants accepted'
    foreach ($targets in @(@('0.113.0', '0.113.0'), @('0.113.00'))) {
        @{ schema = 2; variants = @($targets | ForEach-Object { @{ compatTarget = $_ } }) } |
            ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $fixture
        $rejected = $false
        try { Get-HeadlessRitsuCompatibilityTarget $fixture '0.113.1' | Out-Null } catch {
            if ($_.Exception.Message -notlike 'Invalid or duplicate*') { throw }
            $rejected = $true
        }
        Assert-HostFixture $rejected 'malformed or duplicate variant accepted'
    }
    Write-Output 'HEADLESS_RITSU_SELFTEST_PASS exact/patch/latest/numeric/future/duplicate/invalid'
    return
}

if ($ProfileOnly) {
    $profileFixture = Join-Path ([IO.Path]::GetTempPath()) ('combatsolver-profile-test-' + [Guid]::NewGuid().ToString('N'))
    $sourceProfile = Join-Path $profileFixture 'source'
    $copiedProfile = Join-Path $profileFixture 'copied'
    New-Item -ItemType Directory -Path $sourceProfile, $copiedProfile -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $sourceProfile 'settings.save') -Value 'fixture-original'
    Copy-HeadlessProfileTree $sourceProfile $copiedProfile
    Set-Content -LiteralPath (Join-Path $copiedProfile 'source/settings.save') -Value 'fixture-private'
    Assert-HostFixture ((Get-Content -LiteralPath (Join-Path $sourceProfile 'settings.save') -Raw).Trim() -eq 'fixture-original') 'copied profile mutated source'
    New-Item -ItemType SymbolicLink -Path (Join-Path $sourceProfile 'linked.save') -Target (Join-Path $sourceProfile 'settings.save') | Out-Null
    $rejected = $false
    try { Copy-HeadlessProfileTree $sourceProfile $copiedProfile } catch {
        if ($_.Exception.Message -notlike 'Cannot isolate a profile containing a reparse point:*') { throw }
        $rejected = $true
    }
    Assert-HostFixture $rejected 'profile symlink was not rejected'
    Write-Output "HEADLESS_PROFILE_SELFTEST_PASS copy/source-preservation/reparse-rejection evidence=$profileFixture"
    return
}

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('combatsolver-headless-host-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
$savedInstanceRoot = $env:COMBATSOLVER_HEADLESS_ROOT
$savedHostRoot = $env:COMBATSOLVER_HEADLESS_HOST_ROOT
$script:UnknownGame = $false
$contexts = @()
foreach ($name in @('a', 'b', 'c')) {
    $contexts += @{
        Instance = $name; Root = Join-Path $testRoot $name; GameRoot = Join-Path $testRoot "$name/game"
        HostRoot = $testRoot; LeasePath = Join-Path $testRoot "$name.json"
        Mode = 'parallel'; MemoryMiB = 4096; Cpu = 2; QueueSeconds = 1
        LeaseToken = ''; ArtifactId = 'fixture-build'
    }
}
try {
    $env:COMBATSOLVER_HEADLESS_ROOT = $null
    $env:COMBATSOLVER_HEADLESS_HOST_ROOT = Join-Path $testRoot 'default-host'
    $defaultRepository = Join-Path $testRoot 'repository'
    $defaultSource = Join-Path $testRoot 'source-game'
    New-Item -ItemType Directory -Path $defaultRepository, $defaultSource -Force | Out-Null
    $defaultContext = New-HeadlessRuntimeContext $defaultRepository $defaultSource '' exclusive 4096 2 1
    $expectedDefaultParent = Get-HeadlessCanonicalPath (Join-Path $defaultRepository '.local\headless-instances')
    Assert-HostFixture ($defaultContext.Root.StartsWith(
            $expectedDefaultParent + [IO.Path]::DirectorySeparatorChar,
            [StringComparison]::OrdinalIgnoreCase)) 'default instance root is not repository-local'
    Assert-HostFixture ([IO.Path]::GetPathRoot($defaultContext.Root) -eq [IO.Path]::GetPathRoot($defaultRepository)) `
        'default instance root crossed filesystem roots'

    $snapshotSource = Join-Path $testRoot 'snapshot-source'
    $snapshotBuild = Join-Path $testRoot 'snapshot-build'
    $snapshotRitsu = Join-Path $testRoot 'snapshot-ritsu'
    New-Item -ItemType Directory -Path (Join-Path $snapshotSource 'mods'), $snapshotBuild, `
        (Join-Path $snapshotRitsu 'lib/0.111.0') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $snapshotSource 'SlayTheSpire2.exe') -Value 'game'
    Set-Content -LiteralPath (Join-Path $snapshotSource 'data.pck') -Value 'asset-a'
    $otherMod = Join-Path $snapshotSource 'mods/Other.dll'
    Set-Content -LiteralPath $otherMod -Value 'mod-a'
    Set-Content -LiteralPath (Join-Path $snapshotBuild 'CombatSolver.dll') -Value 'solver'
    Set-Content -LiteralPath (Join-Path $snapshotBuild 'CombatSolver.json') -Value '{}'
    Set-Content -LiteralPath (Join-Path $snapshotRitsu 'lib/0.111.0/STS2-RitsuLib.dll') -Value 'ritsu'
    Set-Content -LiteralPath (Join-Path $snapshotRitsu 'mod_manifest.json') -Value '{}'
    $snapshotContext = New-HeadlessRuntimeContext $defaultRepository $snapshotSource 'cache-fixture' exclusive 4096 2 1
    New-Item -ItemType Directory -Path $snapshotContext.Root -Force | Out-Null
    Initialize-HeadlessRuntimeOwner $snapshotContext
    $snapshotArgs = @($snapshotContext, (Join-Path $snapshotBuild 'CombatSolver.dll'),
        (Join-Path $snapshotBuild 'CombatSolver.json'),
        $snapshotRitsu, (Join-Path $snapshotRitsu 'mod_manifest.json'))
    $firstPlan = Get-HeadlessSnapshotPlan @snapshotArgs
    Assert-HostFixture ($firstPlan.cacheHits -eq 0 -and $firstPlan.hashedFiles -gt 0) 'first snapshot reused uncached hashes'
    Set-HeadlessGameSnapshot $snapshotContext $firstPlan
    $secondPlan = Get-HeadlessSnapshotPlan @snapshotArgs
    Assert-HostFixture ($secondPlan.id -eq $firstPlan.id -and $secondPlan.cacheHits -gt 0) 'unchanged game assets missed cache'
    $legacyRustDir = Join-Path $snapshotSource 'mods/CombatSolver/rust-kernel'
    New-Item -ItemType Directory -Path $legacyRustDir -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $legacyRustDir 'sts2_combat_rs.dll') -Value 'legacy-rust'
    Set-Content -LiteralPath (Join-Path $snapshotSource 'mods/CombatSolver/CombatSolver.MemoryCleaner.exe') -Value 'legacy-cleaner'
    $legacyPlan = Get-HeadlessSnapshotPlan @snapshotArgs
    Assert-HostFixture ($legacyPlan.id -eq $secondPlan.id) 'legacy CombatSolver remnants altered snapshot hash'
    $leakedLegacy = @($legacyPlan.files | Where-Object {
        $_.relative -match '(^|[\\/])rust-kernel([\\/]|$)' -or
            [IO.Path]::GetFileName([string]$_.relative) -ieq 'CombatSolver.MemoryCleaner.exe'
    })
    Assert-HostFixture ($leakedLegacy.Count -eq 0) 'legacy CombatSolver remnants leaked into snapshot plan'
    $modTimestamp = (Get-Item -LiteralPath $otherMod).LastWriteTimeUtc
    Set-Content -LiteralPath $otherMod -Value 'mod-b'
    (Get-Item -LiteralPath $otherMod).LastWriteTimeUtc = $modTimestamp
    $thirdPlan = Get-HeadlessSnapshotPlan @snapshotArgs
    Assert-HostFixture ($thirdPlan.id -ne $secondPlan.id) 'same-size Mod change was not hashed'
    Set-HeadlessGameSnapshot $snapshotContext $thirdPlan
    Assert-HostFixture (-not (Test-Path -LiteralPath (Join-Path $snapshotContext.GameRoot 'mods/CombatSolver/rust-kernel'))) `
        'legacy rust-kernel directory was copied into the fixed game instance'
    Assert-HostFixture (-not (Test-Path -LiteralPath (Join-Path $snapshotContext.GameRoot 'mods/CombatSolver/CombatSolver.MemoryCleaner.exe'))) `
        'legacy CombatSolver.MemoryCleaner.exe was copied into the fixed game instance'
    Assert-HostFixture ((Get-Content -LiteralPath (Join-Path $snapshotContext.GameRoot 'mods/Other.dll') -Raw).Trim() -eq 'mod-b') `
        'changed Mod was not patched into the fixed game instance'
    Set-Content -LiteralPath (Join-Path $snapshotSource 'data.pck') -Value 'asset-b'
    $fourthPlan = Get-HeadlessSnapshotPlan @snapshotArgs
    Assert-HostFixture ($fourthPlan.id -ne $thirdPlan.id) 'game asset metadata change kept stale hash'
    Set-HeadlessGameSnapshot $snapshotContext $fourthPlan
    Assert-HostFixture ((Get-Content -LiteralPath (Join-Path $snapshotContext.GameRoot 'data.pck') -Raw).Trim() -eq 'asset-b') `
        'changed game asset was not patched into the fixed game instance'
    Remove-HeadlessRuntimeInstance $snapshotContext
    Write-Output 'HEADLESS_SNAPSHOT_CACHE_SELFTEST_PASS unchanged-assets/legacy-exclusions/mod-rebuild/game-update'

    $a, $b, $c = $contexts
    Enter-HeadlessHostLease $a $null
    Enter-HeadlessHostLease $b $null
    Assert-HostFixture ((Get-HeadlessHostLeases $a).Count -eq 2) 'two independent parallel instances were not admitted'
    Assert-AdmissionRejected $c

    # A release is token/identity scoped, even when someone presents the path
    # of another live lease. It must not evict either admitted instance.
    $impostor = $a.Clone(); $impostor.LeaseToken = 'wrong-token'
    Exit-HeadlessHostLease $impostor
    Assert-HostFixture (Test-Path -LiteralPath $a.LeasePath) 'wrong token released another launcher'
    $c.Mode = 'exclusive'
    Assert-AdmissionRejected $c
    Exit-HeadlessHostLease $a
    Assert-HostFixture (Test-Path -LiteralPath $b.LeasePath) 'releasing one instance affected its peer'
    Exit-HeadlessHostLease $b
    Enter-HeadlessHostLease $c $null
    Assert-AdmissionRejected $a
    Exit-HeadlessHostLease $c

    $a.Cpu = 9
    Assert-AdmissionRejected $a
    $a.Cpu = 2; $a.MemoryMiB = 24576
    Assert-AdmissionRejected $a
    $a.MemoryMiB = 4096; $script:UnknownGame = $true
    Assert-AdmissionRejected $a
    $script:UnknownGame = $false

    # A reused PID with a different birth is stale, not permission to stop it.
    $identity = Get-HeadlessProcessIdentity ([Diagnostics.Process]::GetCurrentProcess())
    $staleIdentity = $identity.Clone()
    $staleIdentity.birth = ([DateTimeOffset]$identity.birth).AddSeconds(-1).ToString('O')
    Assert-HostFixture (-not (Get-HeadlessIdentityState $staleIdentity).alive) 'PID birth was ignored'
    Write-HeadlessJson $a.LeasePath @{ schemaVersion = 1; state = 'pending'; mode = 'parallel'; cpu = 2;
        memoryMiB = 4096; runtimeRoot = $a.Root; token = 'stale'; game = $null; launcher = $staleIdentity }
    Assert-HostFixture ((Get-HeadlessHostLeases $a).Count -eq 0) 'dead identity did not release stale admission'
    Assert-HostFixture (Get-HeadlessIdentityState $identity).alive 'stale lease cleanup disturbed its unrelated PID'

    # A warm-game record owns its reservation after the request launcher exits.
    # Only this fake game's liveness is stubbed; no executable is spawned.
    $originalIdentityState = ${function:Get-HeadlessIdentityState}
    $script:FakeGameAlive = $true
    function Get-HeadlessIdentityState([object]$Identity) {
        if ($null -ne $Identity -and [int]$Identity.pid -eq 987655) {
            return @{ alive = $script:FakeGameAlive; workingSetMiB = 1024 }
        }
        & $originalIdentityState $Identity
    }
    $a.LeaseToken = 'warm-token'
    Write-HeadlessJson $a.LeasePath @{ schemaVersion = 1; state = 'running'; mode = 'parallel'; cpu = 2;
        memoryMiB = 4096; runtimeRoot = $a.Root; token = $a.LeaseToken; launcher = $null;
        game = @{ pid = 987655; birth = $identity.birth; exe = Join-Path $a.Root 'game\SlayTheSpire2.exe' } }
    Exit-HeadlessHostLease $a
    Assert-HostFixture (Test-Path -LiteralPath $a.LeasePath) 'warm game lost its reservation'
    $script:FakeGameAlive = $false
    Exit-HeadlessHostLease $a
    Assert-HostFixture (-not (Test-Path -LiteralPath $a.LeasePath)) 'exited warm game retained its reservation'

    $cleanupRoot = Join-Path $testRoot 'cleanup-owned-instance'
    $cleanupContext = @{
        Instance = 'cleanup-owned-instance'; Root = $cleanupRoot; GameRoot = Join-Path $cleanupRoot 'game'
        HostRoot = $testRoot; LeasePath = Join-Path $testRoot 'cleanup-owned-instance.json'
        RepositoryRoot = $testRoot; LeaseToken = ''; ArtifactId = ''
    }
    New-Item -ItemType Directory -Path (Join-Path $cleanupRoot 'nested') -Force | Out-Null
    Write-HeadlessJson (Join-Path $cleanupRoot 'instance.json') @{
        schemaVersion = 1; instance = $cleanupContext.Instance
        runtimeRoot = $cleanupRoot; repositoryRoot = $testRoot
    }
    Set-Content -LiteralPath (Join-Path $cleanupRoot 'nested/payload.bin') -Value 'fixture'
    Remove-HeadlessRuntimeInstance $cleanupContext
    Assert-HostFixture (-not (Test-Path -LiteralPath $cleanupRoot)) 'owned runtime instance was not removed'

    Write-Output 'HEADLESS_RUNTIME_SELFTEST_PASS repository-local-default/parallel2/exclusive/resource/unknown/ownership/stale/warm/instance-cleanup'
} finally {
    $env:COMBATSOLVER_HEADLESS_ROOT = $savedInstanceRoot
    $env:COMBATSOLVER_HEADLESS_HOST_ROOT = $savedHostRoot
    # This fresh directory contains only this fixture's leases and lock. Never
    # invoke the game snapshot cleaner or touch a production host pool here.
    foreach ($context in $contexts) { Exit-HeadlessHostLease $context }
    foreach ($file in Get-ChildItem -LiteralPath $testRoot -File) {
        Remove-Item -LiteralPath $file.FullName -Force
    }
    $resolvedTestRoot = Get-HeadlessCanonicalPath $testRoot
    $resolvedTempRoot = Get-HeadlessCanonicalPath ([IO.Path]::GetTempPath())
    if (-not $resolvedTestRoot.StartsWith(
            $resolvedTempRoot + [IO.Path]::DirectorySeparatorChar,
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove headless helper fixture outside its temp root: $resolvedTestRoot"
    }
    Remove-Item -LiteralPath $resolvedTestRoot -Recurse -Force
}
