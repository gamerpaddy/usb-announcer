@echo off
rem Builds UsbAnnouncer.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem No SDK / Visual Studio needed.
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
cd /d "%~dp0"
"%CSC%" /nologo /target:winexe /optimize+ /warn:4 /out:UsbAnnouncer.exe /win32manifest:UsbAnnouncer.manifest ^
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll UsbAnnouncer.cs
if errorlevel 1 (echo BUILD FAILED & exit /b 1)
echo Built %~dp0UsbAnnouncer.exe
