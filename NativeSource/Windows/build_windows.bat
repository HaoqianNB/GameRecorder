@echo off
REM Requires Visual Studio 2017+ (C++ workload) and CMake 3.15+.
REM Output: Assets\Plugins\x86_64\GameRecorderNative.dll  (and x86 / ARM64 if you need them)
setlocal
cd /d "%~dp0"

cmake -S . -B build-x64 -A x64 || goto :error
cmake --build build-x64 --config Release || goto :error
if not exist "..\..\Assets\Plugins\x86_64" mkdir "..\..\Assets\Plugins\x86_64"
copy /Y build-x64\Release\GameRecorderNative.dll "..\..\Assets\Plugins\x86_64\" || goto :error

REM 32-bit build (optional)
REM cmake -S . -B build-x86 -A Win32 && cmake --build build-x86 --config Release
REM if not exist "..\..\Assets\Plugins\x86" mkdir "..\..\Assets\Plugins\x86"
REM copy /Y build-x86\Release\GameRecorderNative.dll "..\..\Assets\Plugins\x86\"

echo.
echo Done: Assets\Plugins\x86_64\GameRecorderNative.dll
echo NOTE: restart the Unity Editor if it had already loaded an older DLL.
goto :eof

:error
echo Build failed.
exit /b 1
