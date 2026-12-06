<#
.SYNOPSIS
    Checks a SubFloat release folder (SPEC 4.8, AC19).

.DESCRIPTION
    Verify (default): the release folder holds exactly the Setup.exe, the portable zip and SHA256SUMS.txt with the
    SPEC names; the sums match; the portable zip and the installer package hold the app, the notices file, no
    debug symbols, no other OS or CPU runtimes, no model weights, no user data or secret files, and no build
    machine paths inside our own managed assemblies; only the portable zip carries portable.flag.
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

# A Windows drive path into a build tree, or a Unix home or runner folder.
$MachinePathPattern = '(?i)[A-Z]:\\[^\x00\r\n"]{0,200}?\\(obj|bin|src)\\|/(home|Users|root|runner)/[A-Za-z0-9._-]+/'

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

function Read-EntryText([System.IO.Compression.ZipArchiveEntry]$entry) {
    $stream = $entry.Open()
    try {
        $buffer = [System.IO.MemoryStream]::new()
        $stream.CopyTo($buffer)
        [System.Text.Encoding]::Latin1.GetString($buffer.ToArray())
    }
    finally {
        $stream.Dispose()
    }
}

# Rules shared by the portable zip (app under current/) and the installer package (app under lib/app/).
function Get-AppContentProblems([System.IO.Compression.ZipArchive]$archive, [string]$appPrefix, [string]$label) {
    $problems = [System.Collections.Generic.List[string]]::new()
    $keep = @($Settings.KeepRuntimes | ForEach-Object { $_.TrimEnd('/') + '/' })

    foreach ($entry in $archive.Entries) {
        $name = $entry.FullName.Replace('\', '/')
        if (-not (Test-StartsWith $name $appPrefix) -or $name.EndsWith('/')) {
            continue
        }

        $relative = $name.Substring($appPrefix.Length)
        $parts = $relative.Split('/')
        $leaf = $parts[-1]
        $extension = [System.IO.Path]::GetExtension($leaf).ToLowerInvariant()

        if ($ForbiddenExtensions -contains $extension) {
            $problems.Add("${label}: forbidden file type: $relative")
        }
        if ($leaf -like '.env*' -or $ForbiddenFileNames -contains $leaf) {
            $problems.Add("${label}: user data or secret file: $relative")
        }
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
            $match = [regex]::Match((Read-EntryText $entry), $MachinePathPattern)
            if ($match.Success) {
                $problems.Add("${label}: build machine path in ${relative}: $($match.Value)")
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
            )
            Get-MissingEntryProblems $entries $required 'portable zip' | ForEach-Object { $problems.Add($_) }
            Get-AppContentProblems $zip 'current/' 'portable zip' | ForEach-Object { $problems.Add($_) }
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
                Get-MissingEntryProblems $entries @("lib/app/$($Settings.MainExe)", "lib/app/$($Settings.Notices)") 'installer' |
                    ForEach-Object { $problems.Add($_) }
                if ($entries | Where-Object { $_ -ieq "lib/app/$($Settings.PortableFlag)" }) {
                    $problems.Add("installer: must not contain $($Settings.PortableFlag)")
                }
                Get-AppContentProblems $zip 'lib/app/' 'installer' | ForEach-Object { $problems.Add($_) }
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
        $appEntries = @($zip.Entries | Where-Object { Test-StartsWith $_.FullName.Replace('\', '/') 'current/' })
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
        Output   = (Get-Content -LiteralPath $out -Raw) + (Get-Content -LiteralPath $err -Raw)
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

        if ($failed) {
            throw 'smoke: failed'
        }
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
            $writer = [System.IO.StreamWriter]::new($zip.CreateEntry($name).Open(), [System.Text.Encoding]::Latin1)
            try {
                $writer.Write([string]$entries[$name])
            }
            finally {
                $writer.Dispose()
            }
        }
    }
    finally {
        $zip.Dispose()
    }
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
        'runtimes/win-x64/whisper.dll'         = 'native'
        'runtimes/win-x64/native/avx2/llama.dll' = 'native'
        'runtimes/vulkan/win-x64/whisper.dll'  = 'native'
        'vi/SubFloat.Core.resources.dll'       = 'vi'
    }
    $machinePath = '/' + 'home' + '/builder/subfloat/obj/SubFloat.Core.pdb'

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
        @{ Name = 'no portable flag'; RemovePortable = @('current/portable.flag'); Expect = 'portable zip: missing current/portable.flag' },
        @{ Name = 'installer flag'; Installer = @{ 'lib/app/portable.flag' = '' }; Expect = 'installer: must not contain portable.flag' },
        @{ Name = 'no root notices'; RemovePortable = @('THIRD_PARTY_NOTICES.md'); Expect = 'portable zip: missing THIRD_PARTY_NOTICES.md' },
        @{ Name = 'no app notices'; RemovePortable = @('current/THIRD_PARTY_NOTICES.md'); Expect = 'portable zip: missing current/THIRD_PARTY_NOTICES.md' },
        @{ Name = 'no installer notices'; RemoveInstaller = @('lib/app/THIRD_PARTY_NOTICES.md'); Expect = 'installer: missing lib/app/THIRD_PARTY_NOTICES.md' },
        @{ Name = 'wrong name case'; After = { param($r) Rename-Item -LiteralPath (Join-Path $r.ReleaseDir $r.Names.Portable) -NewName 'tmp.zip'; Rename-Item -LiteralPath (Join-Path $r.ReleaseDir 'tmp.zip') -NewName ($r.Names.Portable -creplace 'Portable', 'portable') }; Expect = "release: missing SubFloat-$ver-win-x64-Portable.zip" },
        @{ Name = 'extra file'; After = { param($r) Set-Content -LiteralPath (Join-Path $r.ReleaseDir 'RELEASES') -Value 'x' }; Expect = 'release: unexpected file RELEASES' },
        @{ Name = 'no sums'; After = { param($r) Remove-Item -LiteralPath (Join-Path $r.ReleaseDir $r.Names.Sums) }; Expect = 'release: missing SHA256SUMS.txt' },
        @{ Name = 'bad sum'; After = { param($r) Set-Content -LiteralPath (Join-Path $r.ReleaseDir $r.Names.Setup) -Value 'changed' -NoNewline }; Expect = 'checksum mismatch for SubFloat-9.8.7-win-x64-Setup.exe' },
        @{ Name = 'sums missing an entry'; After = { param($r) $p = Join-Path $r.ReleaseDir $r.Names.Sums; Set-Content -LiteralPath $p -Value (Get-Content -LiteralPath $p | Select-Object -First 1) }; Expect = 'does not list SubFloat-9.8.7-win-x64-Portable.zip' },
        @{ Name = 'installer not found'; InstallerPath = 'missing.nupkg'; Expect = 'installer: package not found' }
    )

    $failures = 0
    foreach ($case in $cases) {
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('subfloat-pkgtest-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $root | Out-Null
        try {
            $portable = @{ '.portable' = ''; 'SubFloat.exe' = 'stub'; 'Update.exe' = 'update'; 'THIRD_PARTY_NOTICES.md' = 'notices'; 'current/portable.flag' = '' }
            $installer = @{ 'SubFloat.nuspec' = '<package/>' }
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
