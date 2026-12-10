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
    $providers[0].models[0].protocols += @{id='responses';streaming=$true;tools=$true;contextWindow=8192;maxOutputTokens=1024}
    $providers[0].models[0].protocols[0].reasoningEfforts = @('high')
    $providers[0].models[0].protocols[1].reasoningEfforts = @('low')
    $providers[0].models += @{id='second';protocol='chat';enabled=$true;protocols=@(@{id='chat';streaming=$true;tools=$true;contextWindow=16384;maxOutputTokens=1024})}
    $providers[0].models += @{id='large-output';protocol='chat';enabled=$true;protocols=@(@{id='chat';streaming=$true;tools=$true;contextWindow=1000000;maxOutputTokens=64000})}
    $null = Invoke-RestMethod "$base/settings/providers" -Method Put -ContentType 'application/json' -Body (ConvertTo-Json -InputObject $providers -Depth 20)
    $largeSession = Invoke-RestMethod "$base/sessions" -Method Post -ContentType 'application/json' -Body '{"modelId":"fixture/large-output","harnessId":"general"}'
    foreach ($window in @(8000,16000,64000,1000000)) {
        $configured = Invoke-RestMethod "$base/sessions/$($largeSession.id)/configuration" -Method Patch -ContentType 'application/json' -Body (@{contextTokens=$window} | ConvertTo-Json)
        $expectedOutput = [Math]::Min(4096,[int]($window / 4))
        Assert-That ($configured.contextLimits.reservedOutputTokens -eq $expectedOutput) 'Default output used model capability.'
        $preview = Invoke-RestMethod "$base/sessions/$($largeSession.id)/context"
        Assert-That ($preview.projection.before.inputLimit -gt 0) 'Selected window has no input room.'
    }
    $invalidOutput = Invoke-WebRequest "$base/sessions/$($largeSession.id)/configuration" -Method Patch -ContentType 'application/json' -Body '{"contextTokens":64000,"outputTokens":63999}' -SkipHttpErrorCheck
    Assert-That ($invalidOutput.StatusCode -eq 400) 'Output allowance consumed all input room.'
    $session = Invoke-RestMethod "$base/sessions" -Method Post -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","harnessId":"general"}'
    $id = $session.id
    $context = Invoke-RestMethod "$base/sessions/$id/context"
    Assert-That ($context.autoCompress -eq $true -and $context.projection.before.inputLimit -gt 0) 'Initial context policy or input limit missing.'
    $null = Invoke-RestMethod "$base/sessions/$id/context/policy" -Method Patch -ContentType 'application/json' -Body '{"autoCompress":false}'
    $context = Invoke-RestMethod "$base/sessions/$id/context"
    Assert-That ($context.autoCompress -eq $false) 'Context policy did not save.'
    $missingPolicy = Invoke-WebRequest "$base/sessions/$id/context/policy" -Method Patch -ContentType 'application/json' -Body '{}' -SkipHttpErrorCheck
    Assert-That ($missingPolicy.StatusCode -eq 400) 'Missing policy silently changed setting.'
    $emptyCompression = Invoke-WebRequest "$base/sessions/$id/context/compress" -Method Post -SkipHttpErrorCheck
    Assert-That ($emptyCompression.StatusCode -eq 400) 'Empty compression accepted.'
    $saved = Invoke-RestMethod "$base/sessions/$id/configuration" -Method Patch -ContentType 'application/json' -Body '{"contextTokens":2048,"outputTokens":256}'
    Assert-That ($saved.contextLimits.windowTokens -eq 2048) 'Budget update failed.'
    $saved = Invoke-RestMethod "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","protocol":"responses","reasoningEffort":"low"}'
    Assert-That ($saved.route.protocol -eq 'responses' -and $null -eq $saved.contextLimits) 'Protocol preferences leaked.'
    $null = Invoke-RestMethod "$base/sessions/$id/configuration" -Method Patch -ContentType 'application/json' -Body '{"contextTokens":3072,"outputTokens":512}'
    $null = Invoke-RestMethod "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","protocol":"chat"}'
    $chat = Invoke-RestMethod "$base/sessions/$id"
    Assert-That ($chat.contextLimits.windowTokens -eq 2048) 'Never-run default protocol budget was lost.'
    $null = Invoke-RestMethod "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","protocol":"chat","reasoningEffort":"high"}'
    $null = Invoke-RestMethod "$base/sessions/$id/configuration" -Method Patch -ContentType 'application/json' -Body '{"contextTokens":2048,"outputTokens":256}'
    $saved = Invoke-RestMethod "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","protocol":"responses"}'
    Assert-That ($saved.contextLimits.windowTokens -eq 3072) 'Per-protocol budget was not restored.'
    Assert-That ($saved.reasoningEffort -eq 'low') 'Per-protocol reasoning effort was not restored.'
    $null = Invoke-RestMethod "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/second"}'
    $saved = Invoke-RestMethod "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/fixture"}'
    Assert-That ($saved.route.protocol -eq 'responses' -and $saved.contextLimits.windowTokens -eq 3072) 'Returning to model lost last protocol.'
    $badModel = Invoke-WebRequest "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","protocol":"missing"}' -SkipHttpErrorCheck
    Assert-That ($badModel.StatusCode -eq 409) 'Unavailable protocol accepted.'
    $null = Invoke-RestMethod "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","protocol":"chat"}'
    $workspace = Invoke-RestMethod "$base/settings/workspaces" -Method Post -ContentType 'application/json' -Body (@{path=$fixtureRoot;enable=$true} | ConvertTo-Json)
    $workspaceId = $workspace.selectedId
    $boundSession = Invoke-RestMethod "$base/sessions" -Method Post -ContentType 'application/json' -Body (@{modelId='fixture/fixture';harnessId='coding';workspaceId=$workspaceId} | ConvertTo-Json)
    Assert-That ($boundSession.workspaceId -eq $workspaceId) 'Explicit workspace binding lost.'
    $unboundSession = Invoke-RestMethod "$base/sessions" -Method Post -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","harnessId":"coding"}'
    Assert-That ($null -eq $unboundSession.workspaceId) 'Unbound session acquired a default workspace.'
    $registry = Invoke-RestMethod "$base/settings/workspaces"
    $null = Invoke-RestMethod "$base/settings/workspaces" -Method Put -ContentType 'application/json' -Body (@{enabled=$false;items=$registry.items} | ConvertTo-Json -Depth 20)
    $disabled = Invoke-WebRequest "$base/sessions" -Method Post -ContentType 'application/json' -Body (@{modelId='fixture/fixture';harnessId='coding';workspaceId=$workspaceId} | ConvertTo-Json) -SkipHttpErrorCheck
    Assert-That ($disabled.StatusCode -eq 400) 'Disabled workspace accepted for new binding.'
    $retained = Invoke-RestMethod "$base/sessions/$($boundSession.id)"
    Assert-That ($retained.workspaceId -eq $workspaceId) 'Disabling workspace changed existing binding.'
    $null = Invoke-RestMethod "$base/settings/workspaces" -Method Put -ContentType 'application/json' -Body (@{enabled=$true;items=$registry.items} | ConvertTo-Json -Depth 20)
    $invalid = Invoke-WebRequest "$base/sessions/$id/configuration" -Method Patch -ContentType 'application/json' -Body '{"contextTokens":2048,"outputTokens":2048}' -SkipHttpErrorCheck
    Assert-That ($invalid.StatusCode -eq 400) 'Invalid budget accepted.'
    $path = Join-Path $fixtureRoot "data/harness-sessions/$id.json"
    $compressionSeed = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    $compressionSeed.Messages = @(@{Role='user';Text=('old material '*150)},@{Role='assistant';Text='old answer'},@{Role='user';Text='recent'},@{Role='assistant';Text='recent answer'})
    $compressionSeed | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath $path -Encoding utf8
    $failedCompression = Invoke-WebRequest "$base/sessions/$id/context/compress" -Method Post -SkipHttpErrorCheck
    Assert-That ($failedCompression.StatusCode -eq 502 -and $failedCompression.Content.Contains('原上下文已保留')) 'Upstream compression failure was not actionable.'
    $failedState = Invoke-RestMethod "$base/sessions/$id"
    Assert-That ($failedState.messages.Count -eq 4 -and $failedState.contextOperations[0].status -eq 'failed') 'Failed compression lost history or ledger.'
    $snapshot = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    $runId = [guid]::NewGuid().ToString()
    $snapshot.Runs = @(@{ id=$runId;modelId='fixture/fixture';input='fixture';startedAt=[DateTimeOffset]::UtcNow.ToString('O');status='completed';tools=@(@{round=0;call=@{id='long-result';name='fixture';arguments='{}'};status='completed';result=('x'*9000+'END')});modelCalls=@(@{id=[guid]::NewGuid().ToString();round=0;provider='fixture';requestedModel='fixture';startedAt=[DateTimeOffset]::UtcNow.ToString('O');contextProjection=@{before=@{estimatedInputTokens=10;windowTokens=2048;reservedOutputTokens=256};after=@{estimatedInputTokens=10;windowTokens=2048;reservedOutputTokens=256};toolPreviewCharacters=4000;systemTokens=2;toolDefinitionTokens=3;messageTokens=5;messages=@()}}) })
    $runJson = [regex]::Replace((ConvertTo-Json -InputObject $snapshot.Runs -Depth 40), '"([a-z])([^" ]*)"\s*:', { param($match) '"' + $match.Groups[1].Value.ToUpperInvariant() + $match.Groups[2].Value + '":' })
    $snapshot.Runs = ConvertFrom-Json -InputObject $runJson -AsHashtable -NoEnumerate
    $snapshot | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath $path -Encoding utf8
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
    $saved = Invoke-RestMethod "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/fixture","protocol":"responses"}'
    Assert-That ($saved.contextLimits.windowTokens -eq 3072) 'Protocol preferences lost after restart.'
    $context = Invoke-RestMethod "$base/sessions/$id/context"
    Assert-That ($context.autoCompress -eq $false) 'Context policy was lost on restart.'
    $paused = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    $paused.Runs[0].Status = 'paused'
    $paused | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath $path -Encoding utf8
    $conflict = Invoke-WebRequest "$base/sessions/$id/model" -Method Patch -ContentType 'application/json' -Body '{"modelId":"fixture/second"}' -SkipHttpErrorCheck
    Assert-That ($conflict.StatusCode -eq 409) 'Paused run allowed model changes.'
    $conflict = Invoke-WebRequest "$base/sessions/$id/context/policy" -Method Patch -ContentType 'application/json' -Body '{"autoCompress":true}' -SkipHttpErrorCheck
    Assert-That ($conflict.StatusCode -eq 409) 'Paused run allowed context policy changes.'
    Write-Output 'HTTP context: effective input limit, automatic policy, empty compression rejection, restart and paused exclusion passed.'
    Write-Output 'HTTP stage 5-6: per-protocol/model restoration, unavailable protocol rejection, explicit/unbound/disabled workspace and restart persistence passed.'
    Write-Output 'HTTP: configuration validation, bounded result reads, session isolation and restart persistence passed.'
} finally {
    if ($null -ne $serverProcess -and !$serverProcess.HasExited) { Stop-Process -Id $serverProcess.Id }
}

