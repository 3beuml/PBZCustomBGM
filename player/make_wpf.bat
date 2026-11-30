@echo off
rem Build PBZPlayer.exe (WPF MediaElement version).
rem Uses the .NET Framework 4 C# compiler and locates PresentationCore etc. from the GAC.
rem NOTE: keep this file ASCII-only with CRLF line endings. UTF-8 Chinese comments with
rem LF-only endings get mis-parsed under a GBK console codepage (cmd splits the rem line
rem and echoes "not recognized as an internal or external command"). v0.6.8 fixed.
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe

set WB=
set PC=
set PF=
set SX=
for /d %%D in ("%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\WindowsBase\v4.0_*") do if not defined WB set WB=%%D\WindowsBase.dll
for /d %%D in ("%WINDIR%\Microsoft.NET\assembly\GAC_64\PresentationCore\v4.0_*") do if not defined PC set PC=%%D\PresentationCore.dll
for /d %%D in ("%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\PresentationFramework\v4.0_*") do if not defined PF set PF=%%D\PresentationFramework.dll
for /d %%D in ("%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\System.Xaml\v4.0_*") do if not defined SX set SX=%%D\System.Xaml.dll

"%CSC%" -nologo -target:winexe -r:System.dll -r:System.Core.dll -r:"%WB%" -r:"%PC%" -r:"%PF%" -r:"%SX%" -out:PBZPlayer.exe PBZPlayerWPF.cs
echo Done. PBZPlayer.exe (MediaElement/MP3)
