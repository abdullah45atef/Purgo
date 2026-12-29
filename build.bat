@echo off
setlocal
echo Building Purgo (self-contained single-file win-x64)...
dotnet publish Purgo -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o Release
if %ERRORLEVEL% neq 0 (
    echo Build failed.
    exit /b %ERRORLEVEL%
)
echo Done: Release\Purgo.exe
endlocal
