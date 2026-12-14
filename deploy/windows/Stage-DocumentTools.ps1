#requires -Version 7
param(
    [Parameter(Mandatory)] [string] $Destination,
    [string] $SevenZip = (Join-Path $env:ProgramFiles '7-Zip\7z.exe')
)
$ErrorActionPreference='Stop'
$dest=[IO.Path]::GetFullPath($Destination)
if (Test-Path $dest) { throw "工具发布目录已存在：$dest" }
New-Item -ItemType Directory -Path $dest | Out-Null
$work=Join-Path ([IO.Path]::GetTempPath()) ("fileexport-tools-"+[Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $work | Out-Null
function Get-Package([string] $Url,[string] $Name,[string] $Sha256) {
    $file=Join-Path $work $Name
    Invoke-WebRequest $Url -OutFile $file
    if ((Get-FileHash $file -Algorithm SHA256).Hash -ine $Sha256) { throw "下载校验失败：$Name" }
    return $file
}
try {
    $office=Get-Package 'https://download.documentfoundation.org/libreoffice/stable/26.8.3/win/x86_64/LibreOffice_26.8.3_Win_x86-64.msi' 'LibreOffice.msi' '0E6918C273EABBDBBD800EE0DACBBF130A14C13C2E4CEC861B06DD59E015BF94'
    $officeExtract=Join-Path $work 'office'
    New-Item -ItemType Directory -Path $officeExtract | Out-Null
    $result=Start-Process msiexec.exe -ArgumentList @('/a',('"{0}"' -f $office),('TARGETDIR="{0}"' -f $officeExtract),'/qn','/norestart',('/l*v "{0}"' -f (Join-Path $work 'office-extract.log'))) -Wait -PassThru
    if ($result.ExitCode -ne 0) { Get-Content (Join-Path $work 'office-extract.log') -Tail 60; throw "LibreOffice 解包失败：$($result.ExitCode)" }
    $soffice=Get-ChildItem $officeExtract -Filter soffice.exe -File -Recurse | Where-Object {$_.Directory.Name -eq 'program'} | Select-Object -First 1
    if (!$soffice) { throw 'LibreOffice 解包后缺少 soffice.exe' }
    $officeDest=Join-Path $dest 'LibreOffice'
    Copy-Item -LiteralPath $soffice.Directory.Parent.FullName -Destination $officeDest -Recurse
    Get-ChildItem $officeDest -Filter '*.msi' -File | Remove-Item -Force

    $poppler=Get-Package 'https://github.com/oschwartz10612/poppler-windows/releases/download/v26.09.0-0/Release-26.09.0-0.zip' 'poppler.zip' '7a6f256a0ddf7536182246a5733331bf4677cbcc34f4663774947ad34556c8d0'
    $popExtract=Join-Path $work 'poppler'
    Expand-Archive -LiteralPath $poppler -DestinationPath $popExtract
    $pdf=Get-ChildItem $popExtract -Filter pdftoppm.exe -File -Recurse | Where-Object {$_.Directory.Name -eq 'bin' -and $_.Directory.Parent.Name -eq 'Library'} | Select-Object -First 1
    if (!$pdf) { throw 'Poppler 解包后缺少 pdftoppm.exe' }
    Copy-Item -LiteralPath $pdf.Directory.Parent.Parent.FullName -Destination (Join-Path $dest 'Poppler') -Recurse

    $ocr=Get-Package 'https://github.com/UB-Mannheim/tesseract/releases/download/v5.4.0.20240606/tesseract-ocr-w64-setup-5.4.0.20240606.exe' 'tesseract.exe' 'C885FFF6998E0608BA4BB8AB51436E1C6775C2BAFC2559A19B423E18678B60C9'
    $seven = $SevenZip
    if (!(Test-Path $seven)) { throw '制包机需要 7-Zip 用于解包 Tesseract，用户端不需要。' }
    $ocrExtract=Join-Path $work 'ocr'
    & $seven x $ocr "-o$ocrExtract" -y | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Tesseract 解包失败' }
    $tess=Get-ChildItem $ocrExtract -Filter tesseract.exe -File -Recurse | Select-Object -First 1
    if (!$tess) { throw 'Tesseract 解包后缺少 tesseract.exe' }
    $ocrDest=Join-Path $dest 'Tesseract'
    New-Item -ItemType Directory -Path $ocrDest | Out-Null
    Get-ChildItem -LiteralPath $tess.Directory.FullName -Force | Where-Object {
        $_.Name -notlike '$*' -and $_.Name -notmatch '^(uninstall|uninst).*\.exe$'
    } | Copy-Item -Destination $ocrDest -Recurse
    $languageDir=Join-Path $ocrDest 'tessdata'
    New-Item -ItemType Directory -Path $languageDir -Force | Out-Null
    foreach ($name in @('chi_sim.traineddata','eng.traineddata','LICENSE')) {
        Invoke-WebRequest "https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/4.1.0/$name" -OutFile (Join-Path $languageDir $name)
    }

    # App-local Microsoft C++ runtime from the build machine's redistributable files.
    # No system-wide runtime installation or PATH modification on the target machine.
    $vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $vs= & $vswhere -latest -products '*' -property installationPath
    $crt=Get-ChildItem (Join-Path $vs 'VC\Redist\MSVC') -Directory -Recurse -Filter 'Microsoft.VC*.CRT' |
        Where-Object {$_.Parent.Name -eq 'x64' -and (Test-Path (Join-Path $_.FullName 'vcruntime140.dll'))} |
        Sort-Object {(Get-Item (Join-Path $_.FullName 'vcruntime140.dll')).VersionInfo.FileVersionRaw} -Descending |
        Select-Object -ExpandProperty FullName -First 1
    if (!$crt) { throw '制包机缺少 x64 Visual C++ 可再发行运行库' }
    foreach($bin in @((Join-Path $officeDest 'program'),(Join-Path $dest 'Poppler\Library\bin'),$ocrDest)) {
        Get-ChildItem $crt -Filter '*.dll' | ForEach-Object {
            if (!(Test-Path (Join-Path $bin $_.Name))) { Copy-Item $_.FullName $bin }
        }
    }
    $env:TESSDATA_PREFIX=$languageDir
    & (Join-Path $ocrDest 'tesseract.exe') --list-langs
    if ($LASTEXITCODE -ne 0) { throw 'Tesseract 启动失败' }
    & (Join-Path $dest 'Poppler\Library\bin\pdftoppm.exe') -v
    if ($LASTEXITCODE -ne 0) { throw 'Poppler 启动失败' }
    @(
        'LibreOffice 26.8.3: https://www.libreoffice.org/about-us/licenses/'
        'Source: https://download.documentfoundation.org/libreoffice/src/26.8.3/'
        'Poppler 26.09.0: https://github.com/oschwartz10612/poppler-windows/tree/v26.09.0-0'
        'Source: https://poppler.freedesktop.org/'
        'Tesseract 5.4.0 (UB Mannheim): https://github.com/UB-Mannheim/tesseract/releases/tag/v5.4.0.20240606'
        'Source and license: https://github.com/tesseract-ocr/tesseract/tree/5.4.0'
        'OCR data 4.1.0: https://github.com/tesseract-ocr/tessdata_fast/tree/4.1.0'
        'Microsoft Visual C++ redistributable runtime files (app-local).'
    ) | Set-Content (Join-Path $dest 'THIRD-PARTY.txt') -Encoding utf8
    Write-Host "文档工具已准备：$dest"
}
finally { Remove-Item -LiteralPath $work -Recurse -Force }
