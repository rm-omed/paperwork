param(
    [string] $Python = $env:PAPERWORK_PYTHON,
    [string] $TesseractRoot = $env:PAPERWORK_TESSERACT_ROOT,
    [string] $LanguageData,
    [string] $Compiler,
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version = '1.4.0',
    [switch] $KeepPayload
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
if (-not $Python) {
    $localPython = Join-Path $project '.venv\Scripts\python.exe'
    $cachedPython = Join-Path $project 'bin\paperwork-python.path'
    if (Test-Path -LiteralPath $localPython) {
        $Python = $localPython
    } elseif (Test-Path -LiteralPath $cachedPython) {
        $Python = (Get-Content -Raw -LiteralPath $cachedPython).Trim()
    } else {
        $Python = (Get-Command 'python.exe' -ErrorAction Stop).Source
    }
}
$Python = (Get-Item -LiteralPath $Python).FullName

if (-not $Compiler) {
    $inPath = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($inPath) {
        $Compiler = $inPath.Source
    } else {
        $Compiler = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
    }
}
if (-not (Test-Path -LiteralPath $Compiler -PathType Leaf)) {
    throw 'Install Inno Setup 6.3 or newer or pass the path to ISCC.exe using -Compiler.'
}

if (-not $TesseractRoot) {
    $TesseractRoot = Join-Path $env:ProgramFiles 'Tesseract-OCR'
}
if (-not (Test-Path -LiteralPath (Join-Path $TesseractRoot 'tesseract.exe') -PathType Leaf) -or
    -not (Test-Path -LiteralPath (Join-Path $TesseractRoot 'tessdata\eng.traineddata') -PathType Leaf)) {
    throw 'Install x64 Tesseract with the English model, or pass its installation directory using -TesseractRoot.'
}
$dataSource = Join-Path $TesseractRoot 'tessdata'
$extraModels = @()
foreach ($code in 'ara', 'fra') {
    $model = "$code.traineddata"
    if (Test-Path -LiteralPath (Join-Path $dataSource $model) -PathType Leaf) { continue }
    if (-not $LanguageData -or -not (Test-Path -LiteralPath (Join-Path $LanguageData $model) -PathType Leaf)) {
        throw "Install $model in Tesseract's tessdata folder or pass -LanguageData with the Arabic and French models and their LICENSE."
    }
    $extraModels += Join-Path $LanguageData $model
}
if ($extraModels.Count -gt 0 -and -not (Test-Path -LiteralPath (Join-Path $LanguageData 'LICENSE') -PathType Leaf)) {
    throw 'Include the Tesseract language-model LICENSE file in -LanguageData.'
}

$dotnet = (Get-Command 'dotnet.exe' -ErrorAction Stop).Source
$reader = [IO.BinaryReader]::new([IO.File]::OpenRead($dotnet))
try {
    $reader.BaseStream.Position = 0x3C
    $reader.BaseStream.Position = $reader.ReadInt32() + 4
    if ($reader.ReadUInt16() -ne 0x8664) {
        throw 'Use the x64 .NET SDK to build the x64 installer.'
    }
} finally {
    $reader.Dispose()
}
$dotnetRoot = Split-Path -Parent $dotnet
$desktop = Join-Path $dotnetRoot 'shared\Microsoft.WindowsDesktop.App'
$core = Join-Path $dotnetRoot 'shared\Microsoft.NETCore.App'
$fxr = Join-Path $dotnetRoot 'host\fxr'
$runtimeVersion = Get-ChildItem -LiteralPath $desktop -Directory |
    Where-Object {
        $_.Name -match '^10\.0\.\d+$' -and
        (Test-Path -LiteralPath (Join-Path $core $_.Name)) -and
        (Test-Path -LiteralPath (Join-Path $fxr $_.Name))
    } |
    Sort-Object { [version] $_.Name } -Descending |
    Select-Object -First 1 -ExpandProperty Name
if (-not $runtimeVersion) {
    throw 'The build requires matching .NET 10 x64 Windows Desktop, Core, and host runtime files.'
}

$scratch = Join-Path $project 'tmp\installer-build'
$build = Join-Path $scratch ([guid]::NewGuid().ToString('N'))
$payload = Join-Path $build 'payload'
$installerStage = Join-Path $build 'installer'
$output = Join-Path $project 'output'
$null = New-Item -ItemType Directory -Path $payload, $installerStage, $output -Force

try {
    $env:DOTNET_CLI_HOME = Join-Path $project 'tmp\dotnet'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $projectFile = Join-Path $project 'Paperwork.csproj'
    $publishArgs = @(
        'publish', $projectFile, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
        '-p:AppHostDotNetSearch=AppRelative', '-p:AppHostRelativeDotNet=runtime/dotnet',
        '-p:DebugType=None', "-p:Version=$Version", '-o', $payload, '--nologo'
    )
    & $dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw 'The Paperwork publish step failed.' }

    $runtimeTarget = Join-Path $payload 'runtime\dotnet'
    $null = New-Item -ItemType Directory -Path $runtimeTarget
    foreach ($filename in 'dotnet.exe', 'LICENSE.txt', 'ThirdPartyNotices.txt') {
        Copy-Item -LiteralPath (Join-Path $dotnetRoot $filename) -Destination $runtimeTarget
    }
    foreach ($component in 'host\fxr', 'shared\Microsoft.NETCore.App', 'shared\Microsoft.WindowsDesktop.App') {
        $target = Join-Path $runtimeTarget $component
        $null = New-Item -ItemType Directory -Path $target
        Copy-Item -LiteralPath (Join-Path $dotnetRoot "$component\$runtimeVersion") -Destination $target -Recurse
    }

    $pythonTarget = Join-Path $payload 'runtime\python'
    & $Python -B (Join-Path $PSScriptRoot 'stage_python.py') $pythonTarget
    if ($LASTEXITCODE -ne 0) { throw 'The Python runtime could not be staged.' }
    & (Join-Path $pythonTarget 'python.exe') -B -c 'import os, sys, PIL, numpy, pypdf, pypdfium2, reportlab, charset_normalizer, worker, word_export; from cryptography.hazmat.primitives.ciphers import Cipher; assert sys.flags.isolated; assert sys.base_prefix == os.path.dirname(sys.executable)'
    if ($LASTEXITCODE -ne 0) { throw 'The app-local Python runtime failed its import check.' }

    $ocrTarget = Join-Path $payload 'runtime\tesseract'
    $dataTarget = Join-Path $ocrTarget 'tessdata'
    $null = New-Item -ItemType Directory -Path $dataTarget
    Copy-Item -LiteralPath (Join-Path $TesseractRoot 'tesseract.exe') -Destination $ocrTarget
    Get-ChildItem -LiteralPath $TesseractRoot -File -Filter '*.dll' | Copy-Item -Destination $ocrTarget
    Get-ChildItem -LiteralPath $dataSource -File -Filter '*.traineddata' | Copy-Item -Destination $dataTarget
    if ($extraModels.Count -gt 0) {
        Copy-Item -LiteralPath $extraModels -Destination $dataTarget
        Copy-Item -LiteralPath (Join-Path $LanguageData 'LICENSE') -Destination (Join-Path $dataTarget 'LanguageData-LICENSE.txt')
    }
    Copy-Item -LiteralPath (Join-Path $dataSource 'configs') -Destination $dataTarget -Recurse
    Copy-Item -LiteralPath (Join-Path $dataSource 'pdf.ttf') -Destination $dataTarget
    $vendorDocs = Join-Path $TesseractRoot 'doc'
    if (Test-Path -LiteralPath $vendorDocs -PathType Container) {
        Copy-Item -LiteralPath $vendorDocs -Destination $ocrTarget -Recurse
    }
    & (Join-Path $ocrTarget 'tesseract.exe') --tessdata-dir $dataTarget --list-langs
    if ($LASTEXITCODE -ne 0) { throw 'The app-local OCR runtime failed its language check.' }

    Write-Host "Packaging Paperwork $Version with .NET $runtimeVersion."
    & $Compiler '/Qp' "/DPayload=$payload" "/DOutputFolder=$installerStage" "/DPaperworkVersion=$Version" (Join-Path $PSScriptRoot 'Paperwork.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup could not compile the installer.' }

    $filename = 'Paperwork-Setup-x64.exe'
    $compiled = Join-Path $installerStage $filename
    $release = Join-Path $output $filename
    if ([IO.File]::Exists($release)) {
        $previous = Join-Path $installerStage 'previous-release.exe'
        [IO.File]::Replace($compiled, $release, $previous)
    } else {
        [IO.File]::Move($compiled, $release)
    }
    Get-Item -LiteralPath $release
} finally {
    if ($KeepPayload) {
        Write-Host "Staged application: $payload"
    } else {
        $resolvedScratch = (Resolve-Path -LiteralPath $scratch).ProviderPath
        $resolvedBuild = (Resolve-Path -LiteralPath $build).ProviderPath
        if ((Split-Path -Parent $resolvedBuild) -ne $resolvedScratch -or
            ((Get-Item -LiteralPath $build).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected build path: $resolvedBuild"
        }
        Remove-Item -LiteralPath $resolvedBuild -Recurse -Force
    }
}
