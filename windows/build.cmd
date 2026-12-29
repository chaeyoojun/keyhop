@echo off
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /optimize+ /win32icon:keyhop.ico /resource:head.png,KeyHop.head.png /resource:head-blank.png,KeyHop.head-blank.png /out:KeyHop.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll KeyHop.cs
