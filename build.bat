@echo off
rem Builds DnsPicker.exe with the C# compiler that ships with Windows (.NET Framework 4).
rem Close DNS Picker first, otherwise the .exe is locked.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set REFS=/r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
if not exist app.ico (
  "%CSC%" /nologo /target:winexe /optimize+ /out:DnsPicker.exe %REFS% DnsPicker.cs || goto failed
  rem (written to TEMP first: Windows Security may block new programs from writing into Documents)
  "%~dp0DnsPicker.exe" --make-icon "%TEMP%\DnsPicker-app.ico"
  copy /y "%TEMP%\DnsPicker-app.ico" "%~dp0app.ico" >nul
)
"%CSC%" /nologo /target:winexe /optimize+ /out:DnsPicker.exe /win32icon:app.ico %REFS% DnsPicker.cs || goto failed
echo Built DnsPicker.exe
exit /b 0
:failed
echo Build failed.
pause
exit /b 1
