<#
.SYNOPSIS
  Publica o Headroom (win-x64, sem precisar do .NET instalado) e, se o Inno Setup estiver instalado,
  gera o instalador.

  - artifacts\publish\Headroom.exe: versão portátil, um único arquivo.
  - artifacts\app\: o app em pasta com ReadyToRun, que é o que o instalador leva. Abre mais rápido e usa
    menos memória que o arquivo único, que precisa se descompactar a cada abertura.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File build\publish.ps1
  powershell -ExecutionPolicy Bypass -File build\publish.ps1 -SkipTests -SkipInstaller
#>
param(
    [string]$Configuration = 'Release',
    [switch]$SkipTests,
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $root 'artifacts\publish'
$appDir = Join-Path $root 'artifacts\app'
$installerDir = Join-Path $root 'artifacts\installer'

Push-Location $root
try {
    if (-not $SkipTests) {
        Write-Host '>> Testes' -ForegroundColor Cyan
        dotnet test tests\Headroom.Tests\Headroom.Tests.csproj -c $Configuration
        if ($LASTEXITCODE -ne 0) { throw 'Os testes falharam.' }
    }

    Write-Host '>> Publicando a versão portátil (self-contained, single-file, win-x64)' -ForegroundColor Cyan
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    dotnet publish src\Headroom.App\Headroom.App.csproj -c $Configuration -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish falhou.' }

    $exe = Join-Path $publishDir 'Headroom.exe'
    Write-Host ("   {0} ({1:N1} MB)" -f $exe, ((Get-Item $exe).Length / 1MB))

    Write-Host '>> Publicando a versão do instalador (self-contained, em pasta, ReadyToRun)' -ForegroundColor Cyan
    if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force }
    dotnet publish src\Headroom.App\Headroom.App.csproj -c $Configuration -r win-x64 `
        --self-contained true `
        -p:PublishReadyToRun=true `
        -p:DebugType=none `
        -o $appDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish falhou.' }

    if (-not $SkipInstaller) {
        $iscc = @(
            "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
            "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        ) | Where-Object { Test-Path $_ } | Select-Object -First 1

        if ($iscc) {
            Write-Host '>> Gerando instalador (Inno Setup)' -ForegroundColor Cyan
            New-Item -ItemType Directory -Force $installerDir | Out-Null
            & $iscc "/DPublishDir=$appDir" "/O$installerDir" (Join-Path $root 'installer\Headroom.iss')
            if ($LASTEXITCODE -ne 0) { throw 'O Inno Setup falhou.' }
        }
        else {
            Write-Warning 'Inno Setup 6 não encontrado (https://jrsoftware.org/isdl.php). O instalador não foi gerado.'
        }
    }
}
finally {
    Pop-Location
}
