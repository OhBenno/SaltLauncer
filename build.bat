@echo off
rem Builds SaltLauncher.exe (GUI) and SaltLauncher-selftest.exe (console) with the
rem C# compiler that ships with Windows — no .NET SDK required.
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
rem /codepage:65001 - Program.cs contains non-ASCII UI glyphs; this makes the compiler
rem read it as UTF-8 even if the BOM is ever stripped. Keep Program.cs saved as UTF-8.

rem /win32icon embeds the icon resource (Start menu / Explorer / taskbar file icon);
rem /resource embeds the same ico in the assembly so the window icon loads even when
rem app-icon.ico is not beside the exe. Keep both in sync with app-icon.ico.
rem The geist TTFs are the basalt dashboard's faces (serve/web/app.css): Geist +
rem Geist Mono. They are static weight instances built by tools/fontgen.py from
rem the google/fonts variable TTFs (the same faces basalt ships as woff2). GDI+
rem reads neither woff2 nor the variable 'wght' axis, and silently rejects the
rem outlines fontTools produces when it de-compresses basalt's woff2 bundles, so
rem the instances come from the authoritative TTF sources instead (fonts/OFL.txt).
rem The app unpacks them to %TEMP% at startup; the selftest build embeds none.
"%CSC%" /nologo /codepage:65001 /target:winexe /platform:anycpu /win32manifest:app.manifest ^
  /win32icon:app-icon.ico ^
  /resource:app-icon.ico,SaltLauncher.app-icon.ico ^
  /resource:fonts\geist-400.ttf,SaltLauncher.fonts.geist-400.ttf ^
  /resource:fonts\geist-500.ttf,SaltLauncher.fonts.geist-500.ttf ^
  /resource:fonts\geist-700.ttf,SaltLauncher.fonts.geist-700.ttf ^
  /resource:fonts\geist-mono-400.ttf,SaltLauncher.fonts.geist-mono-400.ttf ^
  /resource:fonts\geist-mono-500.ttf,SaltLauncher.fonts.geist-mono-500.ttf ^
  /out:SaltLauncher.exe ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll ^
  src\Program.cs
if errorlevel 1 goto :fail

"%CSC%" /nologo /codepage:65001 /target:exe /platform:anycpu ^
  /out:SaltLauncher-selftest.exe ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll ^
  src\Program.cs
if errorlevel 1 goto :fail

echo Built SaltLauncher.exe and SaltLauncher-selftest.exe
exit /b 0

:fail
echo BUILD FAILED
exit /b 1