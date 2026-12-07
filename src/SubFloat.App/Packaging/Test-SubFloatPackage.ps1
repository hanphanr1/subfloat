<#
.SYNOPSIS
    Checks a SubFloat release folder (SPEC 4.8, AC19).

.DESCRIPTION
    Verify (default): the release folder holds exactly the Setup.exe, the portable zip and SHA256SUMS.txt with the
    SPEC names, each listed once in the sums, which match; the portable zip and the installer package hold the
    app, the notices file and the required native libraries (local translator, Whisper CPU and Vulkan); nothing
    but the expected entries sits outside the app folder; no archive entry is a debug symbol file, another OS's
    library, a model weight or a user data or secret file; no other OS or CPU runtimes; no build machine paths
    inside our own managed assemblies; only the portable zip carries portable.flag.
    -Smoke (Windows only): unzips the portable build and runs its --self-test, once with --data-dir and once in
    portable mode.
    -SelfTest: runs the checks against synthetic good and bad releases.
#>
[CmdletBinding(DefaultParameterSetName = 'Verify')]
param(
    [Parameter(Mandatory = $true, ParameterSetName = 'Verify')]
    [string]$ReleaseDir,

    [Parameter(Mandatory = $true, ParameterSetName = 'Verify')]
    [string]$Version,

    # The installer payload (vpk's *-full.nupkg, which Setup.exe embeds).
    [Parameter(ParameterSetName = 'Verify')]
    [string]$InstallerPackage,

    [Parameter(ParameterSetName = 'Verify')]
    [switch]$Smoke,

    [Parameter(Mandatory = $true, ParameterSetName = 'SelfTest')]
    [switch]$SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Settings = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'package.psd1')

$ForbiddenExtensions = @(
    '.pdb', '.so', '.dylib', '.metal',
    '.bin', '.ggml', '.gguf', '.onnx', '.safetensors', '.pt', '.pth', '.ckpt', '.tflite', '.weights',
    '.pfx', '.p12', '.pem', '.key', '.snk'
)
$ForbiddenFileNames = @('settings.json', 'secrets.dat')
$ForbiddenTopFolders = @('data', 'models', 'history', 'logs')

# A Windows drive path into a build tree or a user profile, or a Unix home or runner folder.
$MachinePathPattern = '(?i)[A-Z]:\\[^\x00\r\n"]{0,200}?\\(obj|bin|src)\\|[A-Z]:\\Users\\[A-Za-z0-9._-]+\\|/(home|Users|root|runner)/[A-Za-z0-9._-]+/'

function Get-ReleaseNames([string]$ver) {
    [pscustomobject]@{
        Setup    = $Settings.SetupName -f $ver
        Portable = $Settings.PortableName -f $ver
        Sums     = $Settings.SumsName
    }
}

function Get-EntryNames([System.IO.Compression.ZipArchive]$archive) {
    @($archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
}

function Test-StartsWith([string]$text, [string]$prefix) {
    $text.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
}

function Read-EntryBytes([System.IO.Compression.ZipArchiveEntry]$entry) {
    $stream = $entry.Open()
    try {
        $buffer = [System.IO.MemoryStream]::new()
        $stream.CopyTo($buffer)
        , $buffer.ToArray()
    }
    finally {
        $stream.Dispose()
    }
}

# Embedded portable PDBs: a debug directory blob 'MPDB', the uncompressed size (int32), then deflate data.
function Get-EmbeddedPdbs([byte[]]$bytes) {
    $text = [System.Text.Encoding]::Latin1.GetString($bytes)
    $index = $text.IndexOf('MPDB', [StringComparison]::Ordinal)
    while ($index -ge 0 -and $index + 8 -lt $bytes.Length) {
        $size = [System.BitConverter]::ToInt32($bytes, $index + 4)
        if ($size -gt 0 -and $size -le 256MB) {
            try {
                $source = [System.IO.MemoryStream]::new($bytes, $index + 8, $bytes.Length - $index - 8)
                $inflate = [System.IO.Compression.DeflateStream]::new($source, [System.IO.Compression.CompressionMode]::Decompress)
                try {
                    $pdb = [System.IO.MemoryStream]::new()
                    $inflate.CopyTo($pdb)
                    if ($pdb.Length -eq $size) {
                        , $pdb.ToArray()
                    }
                }
                finally {
                    $inflate.Dispose()
                }
            }
            catch [System.IO.InvalidDataException] {
                # Not a compressed PDB: the four bytes were only data that happened to read 'MPDB'.
                $null = $_
            }
        }
        $index = $text.IndexOf('MPDB', $index + 4, [StringComparison]::Ordinal)
    }
}

# Scans the assembly as Latin-1 (UTF-8/ASCII metadata, the CodeView PDB path), as UTF-16LE at both byte
# alignments (string literals), and each embedded portable PDB after inflating it (SourceLink map and other
# whole paths). Portable PDB document names are stored as separate path segments, so the SourceLink map is
# what shows whether source paths were mapped.
function Find-MachinePath([byte[]]$bytes) {
    $texts = @(
        [System.Text.Encoding]::Latin1.GetString($bytes),
        [System.Text.Encoding]::Unicode.GetString($bytes)
    )
    if ($bytes.Length -gt 1) {
        $texts += [System.Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1)
    }
    foreach ($text in $texts) {
        $match = [regex]::Match($text, $MachinePathPattern)
        if ($match.Success) {
            return ': ' + $match.Value
        }
    }
    foreach ($pdb in Get-EmbeddedPdbs $bytes) {
        $match = [regex]::Match([System.Text.Encoding]::Latin1.GetString($pdb), $MachinePathPattern)
        if ($match.Success) {
            return ' (embedded PDB): ' + $match.Value
        }
    }
    $null
}

function Get-FileRuleProblems([string]$path, [string]$label) {
    $leaf = $path.Split('/')[-1]
    if ($ForbiddenExtensions -contains [System.IO.Path]::GetExtension($leaf).ToLowerInvariant()) {
        "${label}: forbidden file type: $path"
    }
    if ($leaf -like '.env*' -or $ForbiddenFileNames -contains $leaf) {
        "${label}: user data or secret file: $path"
    }
}

# Rules shared by the portable zip (app under current/) and the installer package (app under lib/app/).
# Every entry gets the file rules; entries outside the app folder must be in $rootEntries.
function Get-ArchiveProblems([System.IO.Compression.ZipArchive]$archive, [string]$appPrefix, [string[]]$rootEntries, [string]$label) {
    $problems = [System.Collections.Generic.List[string]]::new()
    $keep = @($Settings.KeepRuntimes | ForEach-Object { $_.TrimEnd('/') + '/' })

    foreach ($entry in $archive.Entries) {
        $name = $entry.FullName.Replace('\', '/')
        if ($name.EndsWith('/')) {
            continue
        }
        if (-not (Test-StartsWith $name $appPrefix)) {
            Get-FileRuleProblems $name $label | ForEach-Object { $problems.Add($_) }
            if (-not ($rootEntries | Where-Object { $_ -ceq $name })) {
                $problems.Add("${label}: unexpected root entry: $name")
            }
            continue
        }

        $relative = $name.Substring($appPrefix.Length)
        $parts = $relative.Split('/')
        $leaf = $parts[-1]
        Get-FileRuleProblems $relative $label | ForEach-Object { $problems.Add($_) }

        if ($parts.Count -gt 1 -and $ForbiddenTopFolders -contains $parts[0]) {
            $problems.Add("${label}: user data folder: $relative")
        }
        if ((Test-StartsWith $relative 'runtimes/') -and -not ($keep | Where-Object { Test-StartsWith $relative $_ })) {
            $problems.Add("${label}: foreign native runtime: $relative")
        }
        if ($parts.Count -eq 2 -and $leaf -like '*.resources.dll' -and $Settings.UiCultures -notcontains $parts[0]) {
            $problems.Add("${label}: unneeded satellite culture: $relative")
        }
        # Our managed assemblies only: SubFloat.exe is the .NET app host and the stub is the installer's own binary.
        if ($parts.Count -eq 1 -and $leaf -match '^SubFloat.*\.dll$') {
            $found = Find-MachinePath (Read-EntryBytes $entry)
            if ($found) {
                $problems.Add("${label}: build machine path in ${relative}$found")
            }
        }
    }

    $problems
}

function Get-MissingEntryProblems([string[]]$names, [string[]]$required, [string]$label) {
    foreach ($item in $required) {
        if (-not ($names | Where-Object { $_ -ceq $item })) {
            "${label}: missing $item"
        }
    }
}

function Get-ReleaseProblems([string]$dir, [string]$ver, [string]$installerPackage) {
    $problems = [System.Collections.Generic.List[string]]::new()
    $names = Get-ReleaseNames $ver
    $expected = @($names.Setup, $names.Portable, $names.Sums)
    $present = @(Get-ChildItem -LiteralPath $dir -File | ForEach-Object Name)

    foreach ($file in $expected) {
        if (-not ($present | Where-Object { $_ -ceq $file })) {
            $problems.Add("release: missing $file")
        }
    }
    foreach ($file in $present) {
        if (-not ($expected | Where-Object { $_ -ceq $file })) {
            $problems.Add("release: unexpected file $file")
        }
    }

    $sumsPath = Join-Path $dir $names.Sums
    if (Test-Path -LiteralPath $sumsPath -PathType Leaf) {
        $listed = @{}
        foreach ($line in Get-Content -LiteralPath $sumsPath) {
            if ($line -cmatch '^([0-9a-f]{64})  (\S+)$') {
                if ($listed.ContainsKey($Matches[2])) {
                    $problems.Add("release: $($names.Sums) lists $($Matches[2]) more than once")
                }
                $listed[$Matches[2]] = $Matches[1]
            }
            elseif ($line.Trim()) {
                $problems.Add("release: malformed checksum line: $line")
            }
        }
        foreach ($file in @($names.Setup, $names.Portable)) {
            $path = Join-Path $dir $file
            if (-not $listed.ContainsKey($file)) {
                $problems.Add("release: $($names.Sums) does not list $file")
            }
            elseif ((Test-Path -LiteralPath $path -PathType Leaf) -and
                    $listed[$file] -cne (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()) {
                $problems.Add("release: checksum mismatch for $file")
            }
        }
        foreach ($file in $listed.Keys) {
            if ($file -cne $names.Setup -and $file -cne $names.Portable) {
                $problems.Add("release: $($names.Sums) lists unexpected $file")
            }
        }
    }

    $portablePath = Join-Path $dir $names.Portable
    if (Test-Path -LiteralPath $portablePath -PathType Leaf) {
        $zip = [System.IO.Compression.ZipFile]::OpenRead($portablePath)
        try {
            $entries = Get-EntryNames $zip
            $required = @(
                $Settings.MainExe, 'Update.exe', $Settings.Notices,
                "current/$($Settings.MainExe)", "current/$($Settings.Notices)", "current/$($Settings.PortableFlag)",
                'current/SubFloat.runtimeconfig.json'
            ) + @($Settings.RequiredNatives | ForEach-Object { "current/$_" })
            Get-MissingEntryProblems $entries $required 'portable zip' | ForEach-Object { $problems.Add($_) }
            Get-ArchiveProblems $zip 'current/' $Settings.PortableRootEntries 'portable zip' | ForEach-Object { $problems.Add($_) }
        }
        finally {
            $zip.Dispose()
        }
    }

    if ($installerPackage) {
        if (-not (Test-Path -LiteralPath $installerPackage -PathType Leaf)) {
            $problems.Add("installer: package not found: $installerPackage")
        }
        else {
            $zip = [System.IO.Compression.ZipFile]::OpenRead($installerPackage)
            try {
                $entries = Get-EntryNames $zip
                $required = @("lib/app/$($Settings.MainExe)", "lib/app/$($Settings.Notices)") +
                    @($Settings.RequiredNatives | ForEach-Object { "lib/app/$_" })
                Get-MissingEntryProblems $entries $required 'installer' | ForEach-Object { $problems.Add($_) }
                foreach ($flag in @($entries | Where-Object { $_.Split('/')[-1] -ieq $Settings.PortableFlag })) {
                    $problems.Add("installer: must not contain $($Settings.PortableFlag) ($flag)")
                }
                Get-ArchiveProblems $zip 'lib/app/' $Settings.InstallerRootEntries 'installer' | ForEach-Object { $problems.Add($_) }
            }
            finally {
                $zip.Dispose()
            }
        }
    }

    $problems
}

function Write-SizeReport([string]$dir, [string]$ver) {
    $names = Get-ReleaseNames $ver
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('| File | Size (MB) | Bytes |')
    $lines.Add('|---|---:|---:|')
    foreach ($file in @($names.Setup, $names.Portable, $names.Sums)) {
        $bytes = (Get-Item -LiteralPath (Join-Path $dir $file)).Length
        $lines.Add(('| {0} | {1:N1} | {2} |' -f $file, ($bytes / 1MB), $bytes))
    }

    $zip = [System.IO.Compression.ZipFile]::OpenRead((Join-Path $dir $names.Portable))
    try {
        $appEntries = @($zip.Entries | Where-Object {
                $entryName = $_.FullName.Replace('\', '/')
                (Test-StartsWith $entryName 'current/') -and -not $entryName.EndsWith('/')
            })
        $appBytes = ($appEntries | Measure-Object -Property Length -Sum).Sum
        $lines.Add(('| (portable app, unpacked: {0} files) | {1:N1} | {2} |' -f $appEntries.Count, ($appBytes / 1MB), $appBytes))
    }
    finally {
        $zip.Dispose()
    }

    $lines | ForEach-Object { Write-Output $_ }
    if ($env:GITHUB_STEP_SUMMARY) {
        @("### SubFloat $ver package sizes", '') + $lines | Out-File -LiteralPath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
    }
}

function Invoke-App([string]$exe, [string[]]$arguments, [string]$logDir, [string]$tag) {
    $out = Join-Path $logDir "$tag.out.txt"
    $err = Join-Path $logDir "$tag.err.txt"
    $process = Start-Process -FilePath $exe -ArgumentList $arguments -PassThru -NoNewWindow `
        -RedirectStandardOutput $out -RedirectStandardError $err
    $null = $process.Handle
    if (-not $process.WaitForExit(120000)) {
        $process.Kill($true)
        throw "smoke: $tag did not exit within 120 s"
    }
    $process.WaitForExit()
    [pscustomobject]@{
        ExitCode = $process.ExitCode
        Output   = [string](Get-Content -LiteralPath $out -Raw) + [string](Get-Content -LiteralPath $err -Raw)
    }
}

function Invoke-ReleaseIdleRamSmoke([string]$exe, [string]$root, [string]$ver) {
    $idleDataDir = Join-Path $root 'idle-smoke-data'
    $idleModelsDir = Join-Path $idleDataDir 'models'
    $modelId = 'whisper-tiny'
    $fileName = 'ggml-tiny.bin'
    [long]$expectedBytes = 77691713

    $catalogPath = Join-Path $PSScriptRoot '../../SubFloat.Core/Catalog/catalog.json'
    if (Test-Path -LiteralPath $catalogPath -PathType Leaf) {
        $catalog = Get-Content -LiteralPath $catalogPath -Raw | ConvertFrom-Json
        $entry = @($catalog.entries | Where-Object { $_.id -eq $modelId }) | Select-Object -First 1
        if ($entry) {
            $fileName = [string]$entry.fileName
            $expectedBytes = [long]$entry.bytes
        }
    }

    # Provision a size-matched placeholder file so AppController.Initialize() sees an installed model
    # (file-length check only; subtitles stay OFF and zero model bytes are read) and enters true tray-only
    # AppStatus.Off without opening the first-run SetupWindow.
    $modelDir = Join-Path $idleModelsDir $modelId
    New-Item -ItemType Directory -Path $modelDir -Force | Out-Null
    $modelPath = Join-Path $modelDir $fileName
    $fs = [System.IO.File]::Open($modelPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    $fs.Dispose()
    try {
        & fsutil.exe sparse setflag $modelPath 2>$null | Out-Null
        $global:LASTEXITCODE = 0
    }
    catch {
        $global:LASTEXITCODE = 0
    }
    $fs = [System.IO.File]::Open($modelPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try {
        $fs.SetLength($expectedBytes)
    }
    finally {
        $fs.Dispose()
    }

    $settingsPath = Join-Path $idleDataDir 'settings.json'
    [System.IO.File]::WriteAllText($settingsPath, ('{"schemaVersion":1,"asr":{"modelId":"' + $modelId + '"}}'), [System.Text.UTF8Encoding]::new($false))

    $logFile = Join-Path (Join-Path $idleDataDir 'logs') 'subfloat.log'
    $psi = [System.Diagnostics.ProcessStartInfo]::new($exe)
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.ArgumentList.Add('--data-dir')
    $psi.ArgumentList.Add($idleDataDir)
    $psi.Environment['SUBFLOAT_MODEL_DIR'] = $idleModelsDir

    $proc = [System.Diagnostics.Process]::Start($psi)
    if (-not $proc) {
        throw 'smoke: failed to start Release SubFloat.exe for idle RAM measurement.'
    }

    try {
        $deadline = [System.Diagnostics.Stopwatch]::StartNew()
        $started = $false
        while ($deadline.Elapsed.TotalSeconds -lt 30 -and -not $proc.HasExited) {
            if (Test-Path -LiteralPath $logFile -PathType Leaf) {
                try {
                    $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
                    $stream = [System.IO.FileStream]::new($logFile, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
                    try {
                        $reader = [System.IO.StreamReader]::new($stream)
                        $text = $reader.ReadToEnd()
                        if ($text.Contains(' started (')) {
                            $started = $true
                            break
                        }
                    }
                    finally {
                        $stream.Dispose()
                    }
                }
                catch [System.IO.IOException] {
                    $null = $_
                }
            }
            Start-Sleep -Milliseconds 100
        }

        if (-not $started) {
            throw "smoke: Release SubFloat.exe did not report startup within 30 s (hasExited=$($proc.HasExited))."
        }

        # Settle 3 s in tray-only idle (subtitles OFF, no window open, no model loaded).
        Start-Sleep -Seconds 3
        $proc.Refresh()
        if ($proc.HasExited) {
            throw "smoke: Release SubFloat.exe exited unexpectedly during 3 s idle settle (exit $($proc.ExitCode))."
        }

        $wsMb = [Math]::Round($proc.WorkingSet64 / 1MB, 2)
        $privMb = [Math]::Round($proc.PrivateMemorySize64 / 1MB, 2)
        $pagedMb = [Math]::Round($proc.PagedMemorySize64 / 1MB, 2)

        $modules = @($proc.Modules)
        $wpfUi = @($modules | Where-Object { $_.ModuleName -like 'Wpf.Ui*' } | ForEach-Object { $_.ModuleName })
        $nativeHeavy = @($modules | Where-Object {
                $n = $_.ModuleName
                $n -like '*whisper*' -or $n -like '*ggml*' -or $n -like '*subfloat_ct2*' -or
                $n -like '*ctranslate2*' -or $n -like '*llama*' -or $n -like 'NAudio*' -or
                $n -like '*sherpa-onnx*' -or $n -like '*onnxruntime*'
            } | ForEach-Object { $_.ModuleName })

        Write-Output ("smoke: Release idle RAM (3 s settle, tray-only, subtitles OFF): WorkingSet={0:F2} MB, Private={1:F2} MB, Paged={2:F2} MB, Modules={3}, WpfUiLoaded={4}, NativeAsrCt2Audio={5}" -f $wsMb, $privMb, $pagedMb, $modules.Count, ($wpfUi.Count -gt 0), $nativeHeavy.Count)

        if ($env:GITHUB_STEP_SUMMARY) {
            @(
                "### SubFloat $ver Release idle RAM (tray-only, subtitles OFF, 3 s settle)",
                '',
                '| Metric | Measured |',
                '|---|---:|',
                ('| WorkingSet | {0:F2} MB |' -f $wsMb),
                ('| PrivateMemory | {0:F2} MB |' -f $privMb),
                ('| PagedMemory | {0:F2} MB |' -f $pagedMb),
                ('| Loaded Modules | {0} |' -f $modules.Count),
                ('| Wpf.Ui Loaded | {0} |' -f ($wpfUi.Count -gt 0)),
                ('| ASR/CT2/LLama/NAudio Loaded | {0} |' -f $nativeHeavy.Count),
                ''
            ) | Out-File -LiteralPath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
        }

        if ($wpfUi.Count -gt 0) {
            throw ("smoke: Release idle process unexpectedly loaded Wpf.Ui modules: " + ($wpfUi -join ', '))
        }
        if ($nativeHeavy.Count -gt 0) {
            throw ("smoke: Release idle process unexpectedly loaded ASR/CT2/LLama/NAudio modules: " + ($nativeHeavy -join ', '))
        }
    }
    finally {
        if ($proc) {
            try {
                if (-not $proc.HasExited) {
                    $proc.Kill($true)
                    $null = $proc.WaitForExit(5000)
                }
            }
            catch {
                $null = $_
            }
            finally {
                $proc.Dispose()
            }
        }
    }
}

function Invoke-Smoke([string]$dir, [string]$ver) {
    if (-not $IsWindows) {
        throw 'smoke: runs only on Windows.'
    }

    $names = Get-ReleaseNames $ver
    $root = Join-Path ([System.IO.Path]::GetTempPath()) ('subfloat-smoke-' + [guid]::NewGuid().ToString('N'))
    $unzipped = Join-Path $root 'portable'
    $dataDir = Join-Path $root 'self-test-data'
    New-Item -ItemType Directory -Path $root | Out-Null
    try {
        Expand-Archive -LiteralPath (Join-Path $dir $names.Portable) -DestinationPath $unzipped
        $exe = Join-Path (Join-Path $unzipped 'current') $Settings.MainExe
        $failed = $false

        $runs = @(
            @{ Tag = 'data-dir'; Args = @('--self-test', '--data-dir', "`"$dataDir`""); Mode = 'mode Custom' },
            @{ Tag = 'portable'; Args = @('--self-test'); Mode = 'mode Portable' }
        )
        foreach ($run in $runs) {
            $result = Invoke-App $exe $run.Args $root $run.Tag
            Write-Output "smoke: SubFloat.exe $($run.Args -join ' ') -> exit $($result.ExitCode)"
            Write-Output $result.Output.TrimEnd()
            if ($result.ExitCode -ne 0 -or $result.Output -notmatch 'self-test: passed' -or $result.Output -notmatch [regex]::Escape($run.Mode)) {
                Write-Output "smoke: $($run.Tag) FAILED (expected exit 0, 'self-test: passed' and '$($run.Mode)')"
                $failed = $true
            }
        }

        if (Test-Path -LiteralPath (Join-Path (Join-Path $unzipped 'current') 'data')) {
            Write-Output 'smoke: the self-test wrote a data folder next to the exe'
            $failed = $true
        }
        if (Test-Path -LiteralPath $dataDir) {
            Write-Output 'smoke: the self-test created the --data-dir folder (it must write nothing)'
            $failed = $true
        }

        if ($failed) {
            throw 'smoke: failed'
        }

        Invoke-ReleaseIdleRamSmoke $exe $root $ver
        Write-Output 'smoke: passed'
    }
    finally {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ---------------------------------------------------------------------------------------------------------------
# Self-test: synthetic releases, one good and one per rule.

function New-Zip([string]$path, [hashtable]$entries) {
    $zip = [System.IO.Compression.ZipFile]::Open($path, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $entries.Keys) {
            $stream = $zip.CreateEntry($name).Open()
            try {
                $value = $entries[$name]
                [byte[]]$bytes = [System.Text.Encoding]::Latin1.GetBytes([string]$value)
                if ($value -is [byte[]]) {
                    $bytes = $value
                }
                $stream.Write($bytes, 0, $bytes.Length)
            }
            finally {
                $stream.Dispose()
            }
        }
    }
    finally {
        $zip.Dispose()
    }
}

# A fake assembly whose embedded portable PDB (deflate-compressed, as the compiler writes it) holds the text.
function New-EmbeddedPdbAssembly([string]$pdbText) {
    $raw = [System.Text.Encoding]::Latin1.GetBytes($pdbText)
    $compressed = [System.IO.MemoryStream]::new()
    $deflate = [System.IO.Compression.DeflateStream]::new($compressed, [System.IO.Compression.CompressionLevel]::Optimal, $true)
    $deflate.Write($raw, 0, $raw.Length)
    $deflate.Dispose()
    $parts = @(
        [System.Text.Encoding]::Latin1.GetBytes('MZ assembly body '),
        [System.Text.Encoding]::ASCII.GetBytes('MPDB'),
        [System.BitConverter]::GetBytes([int]$raw.Length),
        $compressed.ToArray()
    )
    $all = [System.IO.MemoryStream]::new()
    foreach ($part in $parts) { $all.Write($part, 0, $part.Length) }
    , $all.ToArray()
}

function New-FakeRelease([string]$root, [string]$ver, [hashtable]$portable, [hashtable]$installer) {
    $names = Get-ReleaseNames $ver
    $releaseDir = Join-Path $root 'release'
    New-Item -ItemType Directory -Path $releaseDir | Out-Null
    New-Zip (Join-Path $releaseDir $names.Portable) $portable
    Set-Content -LiteralPath (Join-Path $releaseDir $names.Setup) -Value 'setup' -NoNewline
    $installerPath = Join-Path $root 'installer.nupkg'
    New-Zip $installerPath $installer
    $sums = foreach ($file in @($names.Setup, $names.Portable)) {
        '{0}  {1}' -f (Get-FileHash -LiteralPath (Join-Path $releaseDir $file) -Algorithm SHA256).Hash.ToLowerInvariant(), $file
    }
    Set-Content -LiteralPath (Join-Path $releaseDir $names.Sums) -Value $sums
    [pscustomobject]@{ ReleaseDir = $releaseDir; Installer = $installerPath; Names = $names }
}

function Invoke-SelfTest {
    $ver = '9.8.7'
    $appFiles = @{
        'SubFloat.exe'                         = 'app /_/src/SubFloat.App/obj/Release/SubFloat.pdb'
        'SubFloat.Core.dll'                    = 'core'
        'SubFloat.runtimeconfig.json'          = '{}'
        'THIRD_PARTY_NOTICES.md'               = 'notices'
        'runtimes/win-x64/native/avx2/llama.dll' = 'native'
        'vi/SubFloat.Core.resources.dll'       = 'vi'
    }
    foreach ($native in $Settings.RequiredNatives) {
        $appFiles[$native] = 'native'
    }
    $machinePath = '/' + 'home' + '/builder/subfloat/obj/SubFloat.Core.pdb'
    $profilePath = 'C:\' + 'Users\builder\.nuget\packages\whisper.net\lib\Whisper.net.dll'
    $mappedPdb = New-EmbeddedPdbAssembly '{"documents":{"/_/*":"https://example.invalid/raw/*"}}'
    $unmappedPdb = New-EmbeddedPdbAssembly ('{"documents":{"' + $machinePath + '*":"https://example.invalid/raw/*"}}')
    $utf16Path = [System.Text.Encoding]::Unicode.GetBytes("core $machinePath")

    $cases = @(
        @{ Name = 'good release'; Expect = $null },
        @{ Name = 'pdb file'; Portable = @{ 'current/SubFloat.pdb' = 'x' }; Expect = 'forbidden file type: SubFloat.pdb' },
        @{ Name = 'linux runtime'; Portable = @{ 'current/runtimes/linux-x64/native/libllama.so' = 'x' }; Expect = 'linux-x64' },
        @{ Name = 'other windows cpu'; Portable = @{ 'current/runtimes/win-arm64/native/llama.dll' = 'x' }; Expect = 'foreign native runtime: runtimes/win-arm64' },
        @{ Name = 'other vulkan os'; Installer = @{ 'lib/app/runtimes/vulkan/linux-x64/x.dll' = 'x' }; Expect = 'installer: foreign native runtime' },
        @{ Name = 'model weights'; Portable = @{ 'current/ggml-small.bin' = 'x' }; Expect = 'forbidden file type: ggml-small.bin' },
        @{ Name = 'gguf weights'; Installer = @{ 'lib/app/qwen.gguf' = 'x' }; Expect = 'installer: forbidden file type: qwen.gguf' },
        @{ Name = 'metal shader'; Portable = @{ 'current/ggml-metal.metal' = 'x' }; Expect = 'forbidden file type: ggml-metal.metal' },
        @{ Name = 'env file'; Portable = @{ 'current/.env.local' = 'x' }; Expect = 'secret file: .env.local' },
        @{ Name = 'user settings'; Portable = @{ 'current/data/settings.json' = '{}' }; Expect = 'user data folder: data/settings.json' },
        @{ Name = 'satellite culture'; Portable = @{ 'current/de/PresentationCore.resources.dll' = 'x' }; Expect = 'unneeded satellite culture: de/' },
        @{ Name = 'machine path'; Portable = @{ 'current/SubFloat.Core.dll' = "core $machinePath" }; Expect = 'build machine path in SubFloat.Core.dll' },
        @{ Name = 'windows machine path'; Installer = @{ 'lib/app/SubFloat.Engines.dll' = 'D:\work\subfloat\src\SubFloat.Engines\obj\SubFloat.Engines.pdb' }; Expect = 'installer: build machine path' },
        @{ Name = 'app host path is upstream'; Portable = @{ 'current/SubFloat.exe' = 'D:\a\_work\1\s\src\native\apphost.pdb' }; Expect = $null },
        @{ Name = 'profile machine path'; Portable = @{ 'current/SubFloat.Engines.dll' = "engines $profilePath" }; Expect = 'build machine path in SubFloat.Engines.dll' },
        @{ Name = 'utf-16 machine path'; Portable = @{ 'current/SubFloat.Core.dll' = $utf16Path }; Expect = 'build machine path in SubFloat.Core.dll' },
        @{ Name = 'embedded pdb machine path'; Installer = @{ 'lib/app/SubFloat.Core.dll' = $unmappedPdb }; Expect = 'installer: build machine path in SubFloat.Core.dll (embedded PDB)' },
        @{ Name = 'embedded pdb mapped paths'; Portable = @{ 'current/SubFloat.Core.dll' = $mappedPdb }; Installer = @{ 'lib/app/SubFloat.Core.dll' = $mappedPdb }; Expect = $null },
        @{ Name = 'no local translator'; RemovePortable = @('current/runtimes/win-x64/native/subfloat_ct2.dll'); Expect = 'portable zip: missing current/runtimes/win-x64/native/subfloat_ct2.dll' },
        @{ Name = 'installer no local translator'; RemoveInstaller = @('lib/app/runtimes/win-x64/native/subfloat_ct2.dll'); Expect = 'installer: missing lib/app/runtimes/win-x64/native/subfloat_ct2.dll' },
        @{ Name = 'no whisper cpu'; RemovePortable = @('current/runtimes/win-x64/ggml-cpu-whisper.dll'); Expect = 'portable zip: missing current/runtimes/win-x64/ggml-cpu-whisper.dll' },
        @{ Name = 'installer no whisper vulkan'; RemoveInstaller = @('lib/app/runtimes/vulkan/win-x64/ggml-vulkan-whisper.dll'); Expect = 'installer: missing lib/app/runtimes/vulkan/win-x64/ggml-vulkan-whisper.dll' },
        @{ Name = 'no streaming runtime'; RemovePortable = @('current/onnxruntime.dll'); Expect = 'portable zip: missing current/onnxruntime.dll' },
        @{ Name = 'installer no streaming recognizer'; RemoveInstaller = @('lib/app/sherpa-onnx-c-api.dll'); Expect = 'installer: missing lib/app/sherpa-onnx-c-api.dll' },
        @{ Name = 'stray portable root file'; Portable = @{ 'notes.txt' = 'x' }; Expect = 'portable zip: unexpected root entry: notes.txt' },
        @{ Name = 'portable root pdb'; Portable = @{ 'Update.pdb' = 'x' }; Expect = 'portable zip: forbidden file type: Update.pdb' },
        @{ Name = 'portable root env'; Portable = @{ '.env' = 'x' }; Expect = 'portable zip: user data or secret file: .env' },
        @{ Name = 'installer root env'; Installer = @{ '.env' = 'x' }; Expect = 'installer: user data or secret file: .env' },
        @{ Name = 'installer root secrets'; Installer = @{ 'secrets.dat' = 'x' }; Expect = 'installer: user data or secret file: secrets.dat' },
        @{ Name = 'installer root weights'; Installer = @{ 'models/ggml-small.bin' = 'x' }; Expect = 'installer: forbidden file type: models/ggml-small.bin' },
        @{ Name = 'installer stray root entry'; Installer = @{ 'tools/readme.txt' = 'x' }; Expect = 'installer: unexpected root entry: tools/readme.txt' },
        @{ Name = 'installer root flag'; Installer = @{ 'portable.flag' = '' }; Expect = 'installer: must not contain portable.flag' },
        @{ Name = 'installer nested flag'; Installer = @{ 'lib/app/runtimes/portable.flag' = '' }; Expect = 'installer: must not contain portable.flag' },
        @{ Name = 'no portable flag'; RemovePortable = @('current/portable.flag'); Expect = 'portable zip: missing current/portable.flag' },
        @{ Name = 'installer flag'; Installer = @{ 'lib/app/portable.flag' = '' }; Expect = 'installer: must not contain portable.flag' },
        @{ Name = 'no root notices'; RemovePortable = @('THIRD_PARTY_NOTICES.md'); Expect = 'portable zip: missing THIRD_PARTY_NOTICES.md' },
        @{ Name = 'no app notices'; RemovePortable = @('current/THIRD_PARTY_NOTICES.md'); Expect = 'portable zip: missing current/THIRD_PARTY_NOTICES.md' },
        @{ Name = 'no installer notices'; RemoveInstaller = @('lib/app/THIRD_PARTY_NOTICES.md'); Expect = 'installer: missing lib/app/THIRD_PARTY_NOTICES.md' },
        @{ Name = 'wrong name case'; After = { param($r) Rename-Item -LiteralPath (Join-Path $r.ReleaseDir $r.Names.Portable) -NewName 'tmp.zip'; Rename-Item -LiteralPath (Join-Path $r.ReleaseDir 'tmp.zip') -NewName ($r.Names.Portable -creplace 'Portable', 'portable') }; Expect = "release: missing SubFloat-$ver-win-x64-Portable.zip" },
        @{ Name = 'extra file'; After = { param($r) Set-Content -LiteralPath (Join-Path $r.ReleaseDir 'RELEASES') -Value 'x' }; Expect = 'release: unexpected file RELEASES' },
        @{ Name = 'no sums'; After = { param($r) Remove-Item -LiteralPath (Join-Path $r.ReleaseDir $r.Names.Sums) }; Expect = 'release: missing SHA256SUMS.txt' },
        @{ Name = 'bad sum'; After = { param($r) Set-Content -LiteralPath (Join-Path $r.ReleaseDir $r.Names.Setup) -Value 'changed' -NoNewline }; Expect = 'checksum mismatch for SubFloat-9.8.7-win-x64-Setup.exe' },
        @{ Name = 'duplicate sum'; After = { param($r) $p = Join-Path $r.ReleaseDir $r.Names.Sums; Add-Content -LiteralPath $p -Value (Get-Content -LiteralPath $p | Select-Object -First 1) }; Expect = 'lists SubFloat-9.8.7-win-x64-Setup.exe more than once' },
        @{ Name = 'sums missing an entry'; After = { param($r) $p = Join-Path $r.ReleaseDir $r.Names.Sums; Set-Content -LiteralPath $p -Value (Get-Content -LiteralPath $p | Select-Object -First 1) }; Expect = 'does not list SubFloat-9.8.7-win-x64-Portable.zip' },
        @{ Name = 'installer not found'; InstallerPath = 'missing.nupkg'; Expect = 'installer: package not found' }
    )

    $failures = 0
    foreach ($case in $cases) {
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('subfloat-pkgtest-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $root | Out-Null
        try {
            $portable = @{ '.portable' = ''; 'SubFloat.exe' = 'stub'; 'Update.exe' = 'update'; 'THIRD_PARTY_NOTICES.md' = 'notices'; 'current/portable.flag' = '' }
            $installer = @{ '[Content_Types].xml' = '<Types/>'; '_rels/.rels' = '<Relationships/>'; 'SubFloat.App.nuspec' = '<package/>' }
            foreach ($key in $appFiles.Keys) {
                $portable["current/$key"] = $appFiles[$key]
                $installer["lib/app/$key"] = $appFiles[$key]
            }
            if ($case.ContainsKey('Portable')) { foreach ($k in $case.Portable.Keys) { $portable[$k] = $case.Portable[$k] } }
            if ($case.ContainsKey('Installer')) { foreach ($k in $case.Installer.Keys) { $installer[$k] = $case.Installer[$k] } }
            if ($case.ContainsKey('RemovePortable')) { foreach ($k in $case.RemovePortable) { $portable.Remove($k) } }
            if ($case.ContainsKey('RemoveInstaller')) { foreach ($k in $case.RemoveInstaller) { $installer.Remove($k) } }

            $release = New-FakeRelease $root $ver $portable $installer
            if ($case.ContainsKey('After')) { & $case.After $release }
            $installerPath = if ($case.ContainsKey('InstallerPath')) { Join-Path $root $case.InstallerPath } else { $release.Installer }

            $problems = @(Get-ReleaseProblems $release.ReleaseDir $ver $installerPath)
            $ok = if ($null -eq $case.Expect) {
                $problems.Count -eq 0
            }
            else {
                [bool]($problems | Where-Object { $_.Contains($case.Expect) })
            }

            if ($ok) {
                Write-Output "package self-test: $($case.Name) ok"
            }
            else {
                $failures++
                $want = if ($null -eq $case.Expect) { 'no problems' } else { "a problem containing '$($case.Expect)'" }
                Write-Output "package self-test: $($case.Name) FAILED: expected $want; got: $($problems -join ' | ')"
            }
        }
        finally {
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    if ($failures -gt 0) {
        Write-Output "package self-test: $failures case(s) failed"
        exit 1
    }
    Write-Output "package self-test: passed ($($cases.Count) cases)"
}

# ---------------------------------------------------------------------------------------------------------------

if ($SelfTest) {
    Invoke-SelfTest
    exit 0
}

$problems = @(Get-ReleaseProblems (Resolve-Path -LiteralPath $ReleaseDir).Path $Version $InstallerPackage)
if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Output "package check: $_" }
    Write-Output "package check: FAILED ($($problems.Count) problem(s))"
    exit 1
}
Write-Output 'package check: passed'
Write-SizeReport (Resolve-Path -LiteralPath $ReleaseDir).Path $Version

if ($Smoke) {
    Invoke-Smoke (Resolve-Path -LiteralPath $ReleaseDir).Path $Version
}
