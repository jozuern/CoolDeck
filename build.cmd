@echo off
rem Builds both programs with the C# compiler that is part of Windows. Close CoolDeck and CasePower first.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /out:CoolDeck.exe CoolDeck.cs || exit /b 1
"%CSC%" /nologo /target:winexe /out:CasePower.exe CasePower.cs || exit /b 1
echo Done.
