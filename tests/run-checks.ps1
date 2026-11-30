param()
$ErrorActionPreference = 'Stop'
$workspaceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$runDirectory = Join-Path $PSScriptRoot ('artifacts/run-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $runDirectory -Force | Out-Null
$gatewayProcess = $null
$previousGatewayUrl = $env:S7_GATEWAY_URL
$previousAiEnabled = $env:Ai__Enabled
$previousPlatformMode = $env:Platform__Mode
$previousWorkerToken = $env:Modeling__WorkerToken
$runModelingHttp = -not [string]::IsNullOrEmpty($env:WCS_TEST_MODELING_DB)
if ($runModelingHttp -and ($env:WCS_TEST_MODELING_DB -notmatch '^wcs_modeling_[a-f0-9]{12}$' -or
    $env:MySql__Database -ne $env:WCS_TEST_MODELING_DB -or $env:MySql__Host -ne '127.0.0.1')) {
    throw 'Modeling HTTP checks require a fresh local MySQL database named wcs_modeling_<12 hex characters>.'
}
Push-Location $workspaceRoot
try {
    & dotnet build backend/WcsGateway/WcsGateway.csproj -p:UseAppHost=false -o "$runDirectory/gateway"
    if ($LASTEXITCODE -ne 0) { throw 'Gateway build failed.' }
    # 检查项目引用网关程序集：构建到独立目录，避免与本机已启动的网关进程争用默认 bin 输出。
    & dotnet build tests/WcsGateway.Checks/WcsGateway.Checks.csproj -p:UseAppHost=false -o "$runDirectory/checks" -v:q
    if ($LASTEXITCODE -ne 0) { throw 'Profile/storage checks build failed.' }
    & dotnet "$runDirectory/checks/WcsGateway.Checks.dll"
    if ($LASTEXITCODE -ne 0) { throw 'Profile/storage checks failed.' }
    & node tests/validate-engine-loader.mjs
    if ($LASTEXITCODE -ne 0) { throw "Engine loading checks failed." }
    & node tests/validate-layout.cjs
    if ($LASTEXITCODE -ne 0) { throw 'Scene regression checks failed.' }
    & node tests/validate-rendering.cjs
    if ($LASTEXITCODE -ne 0) { throw 'Rendering lifecycle checks failed.' }
    & node tests/validate-scene-document.cjs
    if ($LASTEXITCODE -ne 0) { throw 'SceneDocument assembly checks failed.' }
    & node tests/validate-photo-comparison.mjs
    if ($LASTEXITCODE -ne 0) { throw 'Photo comparison projection checks failed.' }
    & node tests/validate-templates.cjs
    if ($LASTEXITCODE -ne 0) { throw 'Template definition checks failed.' }
    & node tests/validate-admin-modeling.mjs
    if ($LASTEXITCODE -ne 0) { throw 'Admin/modeling UI contract checks failed.' }
    & node tests/validate-ai-provider.mjs
    if ($LASTEXITCODE -ne 0) { throw 'AI provider contract checks failed.' }
    & node tools/modeling/build-scene-document.cjs --check
    if ($LASTEXITCODE -ne 0) { throw 'Scene document is out of sync with the layout.' }
    # 模型服务自检只在装有 Python 的开发机执行：服务端不要求 Python，缺失时跳过并提示。
    $python = Get-Command python -ErrorAction SilentlyContinue
    if ($python) {
        & python tests/modeling/check-model-service.py
        if ($LASTEXITCODE -ne 0) { throw 'Model service contract checks failed.' }
    }
    else { Write-Host '跳过模型服务自检（未找到 python）。' }

    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $testPort = $listener.LocalEndpoint.Port
    $listener.Stop()
    $env:S7_GATEWAY_URL = "http://127.0.0.1:$testPort"
    # 对话日志冒烟不发起真实模型调用：强制全局离线（冒烟用的临时项目没有项目级配置）。
    $env:Ai__Enabled = 'false'
    $env:Platform__Mode = 'Workbench'
    if ($runModelingHttp) { $env:Modeling__WorkerToken = [Guid]::NewGuid().ToString('N') }
    $assemblyFile = Join-Path $runDirectory 'gateway/WcsGateway.dll'
    $storeFile = Join-Path $runDirectory 'connections.json'
    $profileFile = Join-Path $workspaceRoot 'backend/WcsGateway/config/plc-profiles.json'
    $gatewayArguments = @(
        ('"' + $assemblyFile + '"'),
        "--Gateway:ListenUrl=$env:S7_GATEWAY_URL",
        ('"--Gateway:ConfigFile=' + $storeFile + '"'),
        ('"--Gateway:ProfilesFile=' + $profileFile + '"')
    )
    $gatewayProcess = Start-Process -FilePath dotnet -ArgumentList $gatewayArguments -PassThru -WindowStyle Hidden `
        -WorkingDirectory (Join-Path $workspaceRoot 'backend/WcsGateway') `
        -RedirectStandardOutput (Join-Path $runDirectory 'gateway.out.log') `
        -RedirectStandardError (Join-Path $runDirectory 'gateway.err.log')
    $ready = $false
    for ($attempt = 0; $attempt -lt 50; $attempt++) {
        if ($gatewayProcess.HasExited) { throw "Gateway exited; see $runDirectory" }
        try {
            $health = Invoke-RestMethod "$env:S7_GATEWAY_URL/api/health" -TimeoutSec 1
            if ($health.status -eq 'ok') { $ready = $true; break }
        } catch { Start-Sleep -Milliseconds 100 }
    }
    if (!$ready) { throw "Gateway did not become ready; see $runDirectory" }
    if ($runModelingHttp) {
        & node tests/validate-modeling-workflows.cjs
        if ($LASTEXITCODE -ne 0) { throw 'Modeling HTTP workflow checks failed.' }
    }
    & node tests/validate-s7-api.cjs
    if ($LASTEXITCODE -ne 0) { throw 'S7 API checks failed.' }
    & node tests/validate-ai-log.cjs $env:S7_GATEWAY_URL
    if ($LASTEXITCODE -ne 0) { throw 'AI conversation log checks failed.' }
    & node tests/validate-s7-profiles.cjs
    if ($LASTEXITCODE -ne 0) { throw 'S7 protocol integration checks failed.' }
    & node tests/validate-s7-simulator.cjs $env:S7_GATEWAY_URL
    if ($LASTEXITCODE -ne 0) { throw 'Local S7 simulator checks failed.' }
    & node tests/validate-s7-simulator-fleet.cjs $env:S7_GATEWAY_URL
    if ($LASTEXITCODE -ne 0) { throw 'Local S7 simulator fleet checks failed.' }
    & node tests/validate-s7-conveyor.cjs $env:S7_GATEWAY_URL
    if ($LASTEXITCODE -ne 0) { throw 'Conveyor S7 simulation checks failed.' }
    Write-Host "All checks passed. Isolated logs: $runDirectory"
} finally {
    if ($gatewayProcess -and !$gatewayProcess.HasExited) { Stop-Process -Id $gatewayProcess.Id }
    $env:S7_GATEWAY_URL = $previousGatewayUrl
    $env:Ai__Enabled = $previousAiEnabled
    $env:Platform__Mode = $previousPlatformMode
    $env:Modeling__WorkerToken = $previousWorkerToken
    Pop-Location
}

