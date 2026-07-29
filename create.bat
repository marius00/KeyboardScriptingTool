@echo off
REM Publish into a clean folder rather than packaging bin\Release directly.
REM bin\Release\net10.0-windows keeps a leftover copy without the native DLLs;
REM publishing to an empty directory makes it impossible to ship that by mistake.

if exist publish rmdir /s /q publish

dotnet publish KST\KST.csproj -c Release -r win-x64 --self-contained false -o publish
if errorlevel 1 exit /b 1

if not exist publish\e_sqlite3.dll (
    echo ERROR: publish\e_sqlite3.dll missing - refusing to build an installer that cannot start.
    exit /b 1
)
if not exist publish\lua54.dll (
    echo ERROR: publish\lua54.dll missing - refusing to build an installer that cannot start.
    exit /b 1
)

Inno\iscc Inno\installer.iss
