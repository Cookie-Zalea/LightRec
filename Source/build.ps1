$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$fx="$env:windir\Microsoft.NET\Framework64\v4.0.30319"
$bin="..\LightRec"
& "$fx\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /out:$bin\LightRec.exe /win32manifest:app.manifest /win32icon:record.ico /r:$bin\NAudio.dll /r:$fx\WPF\WindowsBase.dll /r:$fx\WPF\PresentationCore.dll /r:$fx\WPF\PresentationFramework.dll /r:System.Xaml.dll *.cs
if($LASTEXITCODE){throw "Build failed"}
Compress-Archive -Path $bin,..\Source -DestinationPath ..\LightRec-x64.zip -Force
