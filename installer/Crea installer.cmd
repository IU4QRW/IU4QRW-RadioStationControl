@echo off
rem Crea il file di installazione per Windows. Basta un doppio clic su questo file.
rem Servono .NET (gia' presente con Visual Studio) e Inno Setup 7 (o 6.3 e successivi).
rem Con l'argomento "nopause" non aspetta la pressione di un tasto.
setlocal
rem La cartella dello script va letta PRIMA di spostarsi: dopo, in certi avvii, cambierebbe significato.
set "QUI=%~dp0"
pushd "%QUI%"
if errorlevel 1 goto errore
set "PROGRAMMA=%QUI%publish"

rem Cerca il compilatore di Inno Setup; l'ultima riga trovata (versione piu' recente) vince.
set "ISCC="
if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if exist "%LOCALAPPDATA%\Programs\Inno Setup 7\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 7\ISCC.exe"
if exist "%ProgramFiles(x86)%\Inno Setup 7\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 7\ISCC.exe"
if exist "%ProgramFiles%\Inno Setup 7\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 7\ISCC.exe"
if not defined ISCC goto senza_inno

echo.
echo [1/2] Preparo il programma completo, con .NET incluso...
if exist "%PROGRAMMA%\" rmdir /s /q "%PROGRAMMA%"
dotnet publish "..\IU4QRW-RadioStationControl.csproj" -c Release -r win-x64 --self-contained true -p:SatelliteResourceLanguages=it -o "%PROGRAMMA%" -nologo -v q
if errorlevel 1 goto errore

echo.
echo [2/2] Creo l'installer con Inno Setup...
"%ISCC%" /Qp "IU4QRW Radio station Control.iss"
if errorlevel 1 goto errore

rem Copia l'installer appena creato in "download", la cartella che entra nel repository.
rem Li' resta solo l'ultima versione. Il numero di versione e' quello scritto nel progetto.
set "VER="
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([xml](Get-Content -Raw -LiteralPath (Join-Path $env:QUI '..\IU4QRW-RadioStationControl.csproj'))).Project.PropertyGroup.Version"`) do set "VER=%%v"
if not defined VER goto errore
set "NUOVO=IU4QRW-RadioStationControl-%VER%-Setup.exe"
if not exist "..\download\" mkdir "..\download"
copy /y "output\%NUOVO%" "..\download\%NUOVO%" >nul
if errorlevel 1 goto errore
for %%f in ("..\download\IU4QRW-RadioStationControl-*-Setup.exe") do if /i not "%%~nxf"=="%NUOVO%" del "%%~ff"
rem Il file di versione che il programma legge su GitHub per gli aggiornamenti.
powershell -NoProfile -ExecutionPolicy Bypass -File "%QUI%scrivi-versione.ps1" -Versione %VER%
if errorlevel 1 goto errore

echo.
echo Fatto: l'installer e' il file "%NUOVO%" nella cartella "installer\output".
echo Una copia, con il file di versione, e' nella cartella "download": per pubblicarla usa
echo "Pubblica installer su GitHub.cmd".
if /i "%~1"=="nopause" goto fine
explorer "%~dp0output"
pause
:fine
popd
exit /b 0

:senza_inno
echo.
echo Non trovo Inno Setup. Installalo (gratuito, da jrsoftware.org) e riprova.
goto errore

:errore
echo.
echo Qualcosa non ha funzionato: leggi i messaggi qui sopra.
if /i not "%~1"=="nopause" pause
exit /b 1
