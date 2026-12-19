@echo off
setlocal
pushd "%~dp0"
for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSROOT=%%i"
if not defined VSROOT exit /b 1
if not exist bin mkdir bin
call :build x86 || exit /b 1
call :build x64 || exit /b 1
popd
exit /b 0

:build
setlocal
call "%VSROOT%\VC\Auxiliary\Build\vcvarsall.bat" %1 >nul || exit /b 1
cl /nologo /utf-8 /std:c17 /W4 /O1 /Fo:bin\resampler-%1.obj /Fe:bin\Aurora-%1.exe resampler.c kernel32.lib /link /entry:start /nodefaultlib /subsystem:console /opt:ref /opt:icf /Brepro
exit /b %errorlevel%
