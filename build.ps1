param(
    [ValidateSet('Build', 'Test', 'TestUi', 'Bench', 'Publish', 'Pack')]
    [string]$Task = 'Build',
    # Forwarded to SubFloat.Bench only when -Task Bench (use --help rather than -h in PowerShell).
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$BenchArgs = @()
)

$ErrorActionPreference = 'Stop'

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

Push-Location -LiteralPath $PSScriptRoot
try {
    switch ($Task) {
        'Build' {
            Invoke-DotNet build SubFloat.slnx
        }
        'Test' {
            # AudioDevice tests run in their own CI step, only when the runner has an audio endpoint.
            $filter = 'Category!=LocalLlm&Category!=ModelBase&Category!=AudioDevice&Category!=Gpu&FullyQualifiedName!~.UiSmoke.'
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
            Write-Output 'Publish is added in LC-42.'
        }
        'Pack' {
            Write-Output 'Pack is added in LC-42.'
        }
    }
}
finally {
    Pop-Location
}
