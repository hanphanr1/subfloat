[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Position = 0)]
    [ValidateSet('Build', 'Test', 'TestUi', 'Bench', 'Publish', 'Pack')]
    [string]$Task = 'Build',
    # Publish / Pack: release version (default: the Version property of the app project).
    [string]$Version = '',
    # Publish / Pack: prebuilt Windows subfloat_ct2.dll (default: SUBFLOAT_CT2_NATIVE when it names a .dll,
    # else the native/subfloat-ct2/build.sh output named in package.psd1).
    [string]$Ct2Native = '',
    # Forwarded to SubFloat.Bench only when -Task Bench (use --help rather than -h in PowerShell).
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$BenchArgs = @()
)

$ErrorActionPreference = 'Stop'

$PackagingDir = Join-Path $PSScriptRoot 'src/SubFloat.App/Packaging'
$PublishDir = Join-Path $PSScriptRoot 'artifacts/publish/win-x64'
$VpkDir = Join-Path $PSScriptRoot 'artifacts/vpk'
$ReleaseDir = Join-Path $PSScriptRoot 'artifacts/release'

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

function Invoke-Script([string]$path, [hashtable]$arguments) {
    & $path @arguments
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

function Get-PackageSettings {
    Import-PowerShellDataFile -LiteralPath (Join-Path $PackagingDir 'package.psd1')
}

function Get-ReleaseVersion($settings) {
    if ($Version) {
        return $Version
    }
    $value = (& dotnet msbuild $settings.Project -getProperty:Version) | Select-Object -Last 1
    if ($LASTEXITCODE -ne 0 -or -not $value) {
        throw 'Could not read the Version property of the app project.'
    }
    $value.Trim()
}

function Reset-Directory([string]$path) {
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
    New-Item -ItemType Directory -Path $path | Out-Null
}

# The local translator library (native/subfloat-ct2): returns its path, or $null when it is not there.
function Find-Ct2Native($settings) {
    $path = if ($Ct2Native) {
        $Ct2Native
    }
    elseif ($env:SUBFLOAT_CT2_NATIVE -and $env:SUBFLOAT_CT2_NATIVE.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
        $env:SUBFLOAT_CT2_NATIVE
    }
    else {
        Join-Path $PSScriptRoot $settings.Ct2Native
    }

    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        if ($Ct2Native) {
            throw "subfloat_ct2.dll not found: $path"
        }
        return $null
    }

    $stream = [System.IO.File]::OpenRead($path)
    try {
        $magic = [byte[]]::new(2)
        $read = $stream.Read($magic, 0, 2)
    }
    finally {
        $stream.Dispose()
    }
    if ($read -ne 2 -or $magic[0] -ne 0x4D -or $magic[1] -ne 0x5A) {
        throw "Not a Windows DLL: $path (the package needs the win-x64 subfloat_ct2.dll)."
    }
    (Resolve-Path -LiteralPath $path).Path
}

# Self-contained win-x64 folder (SPEC 4.8): ReadyToRun, no trimming, no single file, symbols embedded with
# source paths mapped (no build machine paths), only the UI cultures and the win-x64 native runtimes.
function Invoke-Publish($settings, [string]$ver, [bool]$requireCt2) {
    $ct2 = Find-Ct2Native $settings
    if (-not $ct2 -and ($requireCt2 -or $IsWindows)) {
        throw ("subfloat_ct2.dll (the default local translator) is missing. Build it with " +
            "native/subfloat-ct2/build.sh or pass -Ct2Native <path to the win-x64 subfloat_ct2.dll>.")
    }

    Reset-Directory $PublishDir
    $icon = Join-Path $PSScriptRoot $settings.Icon
    Invoke-DotNet publish $settings.Project `
        -c Release -r $settings.Runtime --self-contained true -o $PublishDir `
        '-p:PublishReadyToRun=true' '-p:PublishSingleFile=false' '-p:PublishTrimmed=false' `
        '-p:IncludeWindowsRuntimes=true' '-p:DebugType=embedded' '-p:ContinuousIntegrationBuild=true' `
        "-p:ApplicationIcon=$icon" "-p:SatelliteResourceLanguages=$($settings.UiCultures -join '%3B')" `
        "-p:Version=$ver"

    # Native packages copy every OS and CPU; the app only loads the folders listed in KeepRuntimes.
    $runtimes = Join-Path $PublishDir 'runtimes'
    $keep = @($settings.KeepRuntimes | ForEach-Object { (Join-Path $PublishDir $_).TrimEnd('/', '\') })
    if (Test-Path -LiteralPath $runtimes) {
        Get-ChildItem -LiteralPath $runtimes -Recurse -File |
            Where-Object { $file = $_.FullName; -not ($keep | Where-Object { $file.StartsWith($_ + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) }) } |
            Remove-Item -Force
        Get-ChildItem -LiteralPath $runtimes -Recurse -Directory |
            Sort-Object { $_.FullName.Length } -Descending |
            Where-Object { -not (Get-ChildItem -LiteralPath $_.FullName -Force) } |
            Remove-Item -Force
    }

    # Other-OS leftovers outside runtimes/ (e.g. a Metal shader) and any separate symbol files.
    Get-ChildItem -LiteralPath $PublishDir -Recurse -File -Include '*.metal', '*.so', '*.dylib', '*.pdb' | Remove-Item -Force

    $ct2Target = Join-Path $PublishDir 'runtimes/win-x64/native/subfloat_ct2.dll'
    if ($ct2) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $ct2Target) -Force | Out-Null
        Copy-Item -LiteralPath $ct2 -Destination $ct2Target -Force
        Write-Output "Added the local translator library from $ct2"
    }
    else {
        Write-Warning ("subfloat_ct2.dll not found: this cross-built folder has no local translator and is not " +
            'shippable (Pack requires it).')
    }

    if (-not (Test-Path -LiteralPath (Join-Path $PublishDir $settings.Notices) -PathType Leaf)) {
        throw "Publish output is missing $($settings.Notices)."
    }
    Write-Output "Published SubFloat $ver ($($settings.Runtime)) to $PublishDir"
}

function Get-OnlyFile([string]$dir, [string]$pattern) {
    $found = @(Get-ChildItem -LiteralPath $dir -File -Filter $pattern)
    if ($found.Count -ne 1) {
        throw "Expected one $pattern in $dir, found $($found.Count)."
    }
    $found[0].FullName
}

function Add-ZipEntry([System.IO.Compression.ZipArchive]$zip, [string]$name, [string]$sourceFile, [string]$text) {
    $existing = $zip.GetEntry($name)
    if ($existing) {
        $existing.Delete()
    }
    if ($sourceFile) {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $sourceFile, $name, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        return
    }
    $writer = [System.IO.StreamWriter]::new($zip.CreateEntry($name).Open(), [System.Text.UTF8Encoding]::new($false))
    try {
        $writer.Write($text)
    }
    finally {
        $writer.Dispose()
    }
}

# Setup.exe + portable zip via Velopack, renamed per SPEC 4.8, plus SHA256SUMS.txt; then checked and, on
# Windows, smoke-tested (unzipped portable build runs --self-test).
function Invoke-Pack($settings, [string]$ver) {
    $verifier = Join-Path $PackagingDir 'Test-SubFloatPackage.ps1'
    Invoke-Script $verifier @{ SelfTest = $true }

    Invoke-Publish $settings $ver $true
    Invoke-DotNet tool restore

    Reset-Directory $VpkDir
    $tempDir = Join-Path $PSScriptRoot 'artifacts/tmp'
    Reset-Directory $tempDir
    $vpk = if ($IsWindows) { @('vpk', 'pack') } else { @('vpk', '[win]', 'pack') }
    $savedTemp = @($env:TEMP, $env:TMP, $env:TMPDIR)
    try {
        # Velopack stages a full copy of the app in the temp folder; keep it inside artifacts/.
        $env:TEMP = $tempDir
        $env:TMP = $tempDir
        $env:TMPDIR = $tempDir
        Invoke-DotNet @vpk `
            --packId $settings.PackId --packVersion $ver --packTitle $settings.PackTitle --packAuthors $settings.PackAuthors `
            --packDir $PublishDir --mainExe $settings.MainExe --icon (Join-Path $PSScriptRoot $settings.Icon) `
            --runtime $settings.Runtime --delta None --outputDir $VpkDir
    }
    finally {
        $env:TEMP, $env:TMP, $env:TMPDIR = $savedTemp
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    Reset-Directory $ReleaseDir
    $setup = Join-Path $ReleaseDir ($settings.SetupName -f $ver)
    $portable = Join-Path $ReleaseDir ($settings.PortableName -f $ver)
    Copy-Item -LiteralPath (Get-OnlyFile $VpkDir '*-Setup.exe') -Destination $setup
    Copy-Item -LiteralPath (Get-OnlyFile $VpkDir '*-Portable.zip') -Destination $portable

    # Only the portable build stores its data next to the exe; the notices also sit at the top of the zip.
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::Open($portable, [System.IO.Compression.ZipArchiveMode]::Update)
    try {
        Add-ZipEntry $zip "current/$($settings.PortableFlag)" $null "Keep this file to store settings, models, history and logs in the data folder next to SubFloat.exe.`r`n"
        Add-ZipEntry $zip $settings.Notices (Join-Path $PSScriptRoot $settings.Notices) $null
    }
    finally {
        $zip.Dispose()
    }

    $sums = foreach ($file in @($setup, $portable) | Sort-Object { Split-Path -Leaf $_ }) {
        '{0}  {1}' -f (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant(), (Split-Path -Leaf $file)
    }
    [System.IO.File]::WriteAllText((Join-Path $ReleaseDir $settings.SumsName), (($sums -join "`n") + "`n"))

    $check = @{ ReleaseDir = $ReleaseDir; Version = $ver; InstallerPackage = (Get-OnlyFile $VpkDir '*-full.nupkg') }
    if ($IsWindows) {
        $check.Smoke = $true
    }
    else {
        Write-Output 'Smoke test skipped: it runs the unzipped portable build, which needs Windows.'
    }
    Invoke-Script $verifier $check
}

Push-Location -LiteralPath $PSScriptRoot
try {
    switch ($Task) {
        'Build' {
            Invoke-DotNet build SubFloat.slnx
        }
        'Test' {
            # AudioDevice, OverlayRealtimeGate, and ReplayGate tests run in their own CI jobs.
            $filter = 'Category!=LocalLlm&Category!=ModelBase&Category!=AudioDevice&Category!=OverlayRealtimeGate&Category!=ReplayGate&Category!=Gpu&FullyQualifiedName!~.UiSmoke.'
            Invoke-DotNet test SubFloat.slnx --filter $filter --logger trx
        }
        'TestUi' {
            Invoke-DotNet test tests/SubFloat.App.Tests --filter 'FullyQualifiedName~.UiSmoke.' --logger trx
        }
        'Bench' {
            # Quoted: a bare -- would end PowerShell's own argument parsing instead of reaching dotnet run.
            Invoke-DotNet run --project tools/SubFloat.Bench -c Release '--' @BenchArgs
        }
        'Publish' {
            $settings = Get-PackageSettings
            Invoke-Publish $settings (Get-ReleaseVersion $settings) $false
        }
        'Pack' {
            $settings = Get-PackageSettings
            Invoke-Pack $settings (Get-ReleaseVersion $settings)
        }
    }
}
finally {
    Pop-Location
}
