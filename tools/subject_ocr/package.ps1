param(
    [Parameter(Mandatory = $true)]
    [string] $PublishDirectory,
    [string] $PythonHome,
    [string] $SitePackages,
    [string] $ModelDirectory
)

$ErrorActionPreference = 'Stop'
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($PythonHome)) {
    $PythonHome = Join-Path $env:LOCALAPPDATA 'Programs\AcceptanceExtractorPython313'
}
if ([string]::IsNullOrWhiteSpace($SitePackages)) {
    $SitePackages = Join-Path $scriptRoot '..\..\.ocr-venv\Lib\site-packages'
}
if ([string]::IsNullOrWhiteSpace($ModelDirectory)) {
    $ModelDirectory = Join-Path $env:USERPROFILE '.paddlex\official_models\en_PP-OCRv5_mobile_rec'
}
$publish = [System.IO.Path]::GetFullPath($PublishDirectory)
$runtime = Join-Path $publish 'subject-ocr'
$pythonTarget = Join-Path $runtime 'python'
$siteTarget = Join-Path $pythonTarget 'Lib\site-packages'
$modelTarget = Join-Path $runtime 'models\en_PP-OCRv5_mobile_rec'

foreach ($required in @(
    (Join-Path $publish 'AcceptanceFormExtractor.exe'),
    (Join-Path $PythonHome 'python.exe'),
    (Join-Path $PythonHome 'python313.dll'),
    (Join-Path $SitePackages 'paddleocr'),
    (Join-Path $SitePackages 'paddle'),
    (Join-Path $ModelDirectory 'inference.json'),
    (Join-Path $ModelDirectory 'inference.pdiparams'),
    (Join-Path $PSScriptRoot 'worker.py')
)) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Required OCR package input is missing: $required"
    }
}

New-Item -ItemType Directory -Force -Path $pythonTarget, $siteTarget, $modelTarget | Out-Null
Copy-Item -Path (Join-Path $PythonHome '*') -Destination $pythonTarget -Recurse -Force
$null = & robocopy $SitePackages $siteTarget /E /COPY:DAT /R:2 /W:1 /NFL /NDL /NP
if ($LASTEXITCODE -ge 8) { throw "Copying the OCR Python packages failed (robocopy exit $LASTEXITCODE)." }
$null = & robocopy $ModelDirectory $modelTarget /E /COPY:DAT /R:2 /W:1 /NFL /NDL /NP
if ($LASTEXITCODE -ge 8) { throw "Copying the OCR model failed (robocopy exit $LASTEXITCODE)." }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'worker.py') -Destination (Join-Path $runtime 'worker.py') -Force

@'
Subject OCR runs locally using PaddleOCR PP-OCRv5 English recognition.
PDF subject-row images and extracted text are not transmitted to a network service.
Model: en_PP-OCRv5_mobile_rec
Runtime: Python 3.13, PaddlePaddle 3.3.1, PaddleOCR 3.3.1
Python Software Foundation, PaddlePaddle, and PaddleOCR third-party notices are included in the runtime package and their respective installed distributions.
'@ | Set-Content -LiteralPath (Join-Path $runtime 'NOTICE.txt') -Encoding utf8

Write-Output "Packaged offline subject OCR runtime to $runtime"
