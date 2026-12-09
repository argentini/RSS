$ErrorActionPreference = "Stop"
Set-Location -LiteralPath $PSScriptRoot

foreach ($project in @("src/Generator", "src/Generator.Tests")) {
    foreach ($directory in @("bin", "obj")) {
        $path = Join-Path $project $directory
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse -Force
        }
    }
}

dotnet restore Generator.slnx
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}
