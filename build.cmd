@echo off
setlocal
pushd "%~dp0" || exit /b 1
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /win32icon:CodexSwitch.ico /out:CodexSwitch.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /resource:project_sync.py,project_sync.py Profiles.cs Desktop.cs Picker.cs StateOwners.cs ProjectSync.cs
set "build_status=%errorlevel%"
popd
exit /b %build_status%
