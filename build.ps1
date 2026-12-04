param(
    [ValidateSet('Build', 'Test', 'TestUi', 'Publish', 'Pack')]
    [string]$Task = 'Build'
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
            Invoke-DotNet build PhuDe.slnx
        }
        'Test' {
            $filter = 'Category!=LocalLlm&Category!=ModelBase&Category!=Gpu&FullyQualifiedName!~.UiSmoke.'
            Invoke-DotNet test PhuDe.slnx --filter $filter --logger trx
        }
        'TestUi' {
            Invoke-DotNet test tests/PhuDe.App.Tests --filter 'FullyQualifiedName~.UiSmoke.' --logger trx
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
