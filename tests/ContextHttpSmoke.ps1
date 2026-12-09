param([string]$ServerDll = "$PSScriptRoot/../.artifacts-agent/context-server/MinGo.Agents.Server.dll", [int]$Port = 5198)
$ErrorActionPreference = 'Stop'
$ServerDll = (Resolve-Path -LiteralPath $ServerDll).Path
$fixtureRoot = Join-Path (Split-Path $PSScriptRoot -Parent) ('.artifacts-agent/context-http-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
$base = "http://127.0.0.1:$Port/api"
$serverProcess = $null
function Start-TestServer {
    $script:serverProcess = Start-Process dotnet -ArgumentList @($ServerDll, '--urls', "http://127.0.0.1:$Port", '--contentRoot', $fixtureRoot) -WindowStyle Hidden -PassThru -RedirectStandardOutput "$fixtureRoot/server.log" -RedirectStandardError "$fixtureRoot/server.err"
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        try { $null = Invoke-RestMethod "$base/models"; return } catch { Start-Sleep -Milliseconds 200 }
    }
    throw 'Test server did not start.'
}
function Assert-That($condition, $message) { if (!$condition) { throw $message } }
try {
    Start-TestServer
    $providers = @(@{ id='fixture';kind='compatible';endpoint='http://127.0.0.1:9/v1';useBaseAddress=$true;discoverModels=$false;authentication='none';models=@(@{id='fixture';protocol='chat';enabled=$true;protocols=@(@{id='chat';streaming=$true;tools=$true;contextWindow=16384;maxOutputTokens=1024})}) })
    $null = Invoke-RestMethod "$base/settings/providers" -Method Put -ContentType 'application/json' -Body (ConvertTo-Json -InputObject $providers -Depth 20)
    $session = Invoke-RestMethod "$base/sessions" -Method Post -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","harnessId":"general"}'
    $id = $session.id
    $saved = Invoke-RestMethod "$base/sessions/$id/configuration" -Method Patch -ContentType 'application/json' -Body '{"contextTokens":2048,"outputTokens":256}'
    Assert-That ($saved.contextLimits.windowTokens -eq 2048) 'Budget update failed.'
    $invalid = Invoke-WebRequest "$base/sessions/$id/configuration" -Method Patch -ContentType 'application/json' -Body '{"contextTokens":2048,"outputTokens":2048}' -SkipHttpErrorCheck
    Assert-That ($invalid.StatusCode -eq 400) 'Invalid budget accepted.'
    $path = Join-Path $fixtureRoot "data/harness-sessions/$id.json"
    $snapshot = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    $runId = [guid]::NewGuid().ToString()
    $snapshot.Runs = @(@{ id=$runId;modelId='fixture/fixture';input='fixture';startedAt=[DateTimeOffset]::UtcNow.ToString('O');status='completed';tools=@(@{round=0;call=@{id='long-result';name='fixture';arguments='{}'};status='completed';result=('x'*9000+'END')});modelCalls=@(@{id=[guid]::NewGuid().ToString();round=0;provider='fixture';requestedModel='fixture';startedAt=[DateTimeOffset]::UtcNow.ToString('O');contextProjection=@{before=@{estimatedInputTokens=10;windowTokens=2048;reservedOutputTokens=256};after=@{estimatedInputTokens=10;windowTokens=2048;reservedOutputTokens=256};toolPreviewCharacters=4000;systemTokens=2;toolDefinitionTokens=3;messageTokens=5;messages=@()}}) })
    $fixtureJson = [regex]::Replace(($snapshot | ConvertTo-Json -Depth 40), '"([a-z])([^" ]*)"\s*:', { param($match) '"' + $match.Groups[1].Value.ToUpperInvariant() + $match.Groups[2].Value + '":' }); $fixtureJson | Set-Content -LiteralPath $path -Encoding utf8
    $page = Invoke-RestMethod "$base/sessions/$id/runs/$runId/tools/long-result/result?offset=8000&limit=1000"
    Assert-That ($page.text.Length -eq 1000 -and $page.nextOffset -eq 9000) 'Bounded HTTP page failed.'
    $invalid = Invoke-WebRequest "$base/sessions/$id/runs/$runId/tools/long-result/result?offset=-1" -SkipHttpErrorCheck
    Assert-That ($invalid.StatusCode -eq 400) 'Invalid result offset accepted.'
    $other = [guid]::NewGuid()
    $missing = Invoke-WebRequest "$base/sessions/$other/runs/$runId/tools/long-result/result" -SkipHttpErrorCheck
    Assert-That ($missing.StatusCode -eq 404) 'Result leaked across sessions.'
    Stop-Process -Id $serverProcess.Id
    $serverProcess.WaitForExit()
    Start-TestServer
    $page = Invoke-RestMethod "$base/sessions/$id/runs/$runId/tools/long-result/result?offset=9000"
    Assert-That ($page.text -eq 'END' -and $null -eq $page.nextOffset) 'Result lost after restart.'
    $run = Invoke-RestMethod "$base/sessions/$id/runs/$runId"
    Assert-That ($run.modelCalls[0].contextProjection.after.windowTokens -eq 2048) 'Diagnostics lost after restart.'
    $saved = Invoke-RestMethod "$base/sessions/$id"
    Assert-That ($saved.contextLimits.windowTokens -eq 2048) 'Budget lost after restart.'
    Write-Output 'HTTP: configuration validation, bounded result reads, session isolation and restart persistence passed.'
} finally {
    if ($null -ne $serverProcess -and !$serverProcess.HasExited) { Stop-Process -Id $serverProcess.Id }
}

