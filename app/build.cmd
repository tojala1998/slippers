@echo off
rem Rebuilds Slippers.exe with the compiler that comes with Windows.
cd /d "%~dp0"
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /out:"Slippers.exe" /win32icon:Slippers.ico /win32manifest:app.manifest /r:System.dll,System.Web.Extensions.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Net.Http.dll,Microsoft.Web.WebView2.Core.dll,Microsoft.Web.WebView2.WinForms.dll Slippers.cs Setup.cs
