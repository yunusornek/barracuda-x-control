$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $taskRoot
try {
    dotnet run --project tests/BarracudaX.Checks/BarracudaX.Checks.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Checks failed' }
    $taskPublish = Join-Path $taskRoot 'artifacts/publish'
    dotnet publish src/BarracudaX/BarracudaX.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $taskPublish
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
    Copy-Item -LiteralPath LICENSE,NOTICE -Destination $taskPublish -Force
    Copy-Item -LiteralPath licenses/HidSharp-LICENSE.txt -Destination $taskPublish -Force
    Compress-Archive -LiteralPath (Join-Path $taskPublish 'BarracudaX.exe'),(Join-Path $taskPublish 'LICENSE'),(Join-Path $taskPublish 'NOTICE'),(Join-Path $taskPublish 'HidSharp-LICENSE.txt') -DestinationPath artifacts/BarracudaX-win-x64.zip -Force
    Get-FileHash -LiteralPath artifacts/BarracudaX-win-x64.zip -Algorithm SHA256 | ForEach-Object { "$($_.Hash.ToLower())  BarracudaX-win-x64.zip" } | Set-Content -LiteralPath artifacts/SHA256SUMS.txt -Encoding ascii
    Get-FileHash -LiteralPath (Join-Path $taskPublish 'BarracudaX.exe') -Algorithm SHA256 | ForEach-Object { "$($_.Hash.ToLower())  BarracudaX.exe" } | Add-Content -LiteralPath artifacts/SHA256SUMS.txt -Encoding ascii
} finally { Pop-Location }
