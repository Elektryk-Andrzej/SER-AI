[CmdletBinding()]
param(
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$publishRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot 'publish'))
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $publishRoot ('raspberry-pi-arm64-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
$outputPath = [IO.Path]::GetFullPath($OutputDirectory, $repoRoot)
if (!$outputPath.StartsWith($publishRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose an output directory inside this repository''s publish directory.'
}
if (Test-Path -LiteralPath $outputPath) {
    throw "Output already exists: $outputPath. Choose a new directory to avoid mixing old and new DLLs."
}

Push-Location $repoRoot
try {
    & dotnet publish 'SER-AI/SER-AI.csproj' -c Release -r linux-arm64 --self-contained true `
        -p:PublishTrimmed=false -p:PublishSingleFile=false -p:PublishReadyToRun=false -o $outputPath
    if ($LASTEXITCODE -ne 0) { throw 'ARM64 publish failed.' }

    & dotnet run --project 'tools/Arm64Pack/Arm64Pack.csproj' -c Release -- $outputPath
    if ($LASTEXITCODE -ne 0) { throw 'ARM64 dependency preparation or audit failed. Do not deploy this output.' }

    Copy-Item -LiteralPath 'ser-ai.example.json' -Destination (Join-Path $outputPath 'ser-ai.example.json')
    foreach ($name in @('check-pi.sh', 'ser-ai.service', 'DEPLOYMENT.md')) {
        $content = [IO.File]::ReadAllText((Join-Path $repoRoot "deploy/pi/$name")).Replace("`r`n", "`n")
        [IO.File]::WriteAllText((Join-Path $outputPath $name), $content, [Text.UTF8Encoding]::new($false))
    }
    foreach ($privatePath in @('ser-ai.json', 'logs', 'data')) {
        if (Test-Path -LiteralPath (Join-Path $outputPath $privatePath)) {
            throw "Unexpected private runtime file in package: $privatePath"
        }
    }

    $archive = $outputPath + '.tar.gz'
    & tar -czf $archive -C $outputPath .
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the deployment archive.' }
    $checksum = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($archive + '.sha256', "$checksum  $([IO.Path]::GetFileName($archive))`n", [Text.UTF8Encoding]::new($false))
    Write-Host "Prepared: $outputPath"
    Write-Host "Upload:   $archive"
    Write-Host 'Next: extract on the Pi and run bash check-pi.sh. No credentials are included.'
} finally {
    Pop-Location
}
