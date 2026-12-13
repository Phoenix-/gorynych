@echo off
setlocal
set "vswhere=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq delims=" %%i in (`"%vswhere%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "vsroot=%%i"
if not defined vsroot (echo Visual Studio C++ tools were not found. & exit /b 1)
set "arch=x64"
if /i "%~4"=="win-arm64" set "arch=arm64"
call "%vsroot%\Common7\Tools\VsDevCmd.bat" -no_logo -arch=%arch% >nul || exit /b 1
if /i "%~3"=="true" (
  cl /nologo /c /O2 /MT /DSQLITE_THREADSAFE=1 /DSQLITE_DEFAULT_SYNCHRONOUS=2 /DSQLITE_DEFAULT_WAL_SYNCHRONOUS=2 /Fo"%~2\sqlite.obj" "%~1\sqlite3.c" || exit /b 1
  lib /nologo /OUT:"%~2\e_sqlite3.lib" "%~2\sqlite.obj" || exit /b 1
) else (
  cl /nologo /LD /O2 /MT /DSQLITE_THREADSAFE=1 /DSQLITE_DEFAULT_SYNCHRONOUS=2 /DSQLITE_DEFAULT_WAL_SYNCHRONOUS=2 "/DSQLITE_API=__declspec(dllexport)" /Fo"%~2\sqlite.obj" "%~1\sqlite3.c" /link /OUT:"%~2\e_sqlite3.dll" /IMPLIB:"%~2\sqlite-import.lib" || exit /b 1
)
