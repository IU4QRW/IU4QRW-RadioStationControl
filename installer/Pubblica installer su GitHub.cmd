@echo off
rem Prepara la pubblicazione di una versione nella sezione "Releases" del repository: apre la pagina gia'
rem compilata (con la spunta "pre-release" = versione BETA) e mostra i due file da trascinarci dentro.
rem Non pubblica nulla da solo e non usa password: pubblichi tu dal browser. Con l'argomento "stabile" la
rem spunta beta non viene proposta (usalo solo per una versione gia' verificata e nuova). Con "prova"
rem mostra soltanto che cosa aprirebbe.
setlocal
set "QUI=%~dp0"
set "SITO=https://github.com/IU4QRW/IU4QRW-RadioStationControl"

rem La versione e' quella scritta nel progetto.
set "VER="
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([xml](Get-Content -Raw -LiteralPath (Join-Path $env:QUI '..\IU4QRW-RadioStationControl.csproj'))).Project.PropertyGroup.Version"`) do set "VER=%%v"
if not defined VER goto senza_versione

set "FILE=%QUI%..\download\IU4QRW-RadioStationControl-%VER%-Setup.exe"
set "DATI=%QUI%..\download\ultima-versione.json"
if not exist "%FILE%" goto senza_file
if not exist "%DATI%" goto senza_file
set "BETA=&prerelease=1"
if /i "%~1"=="stabile" set "BETA="
set "PAGINA=%SITO%/releases/new?tag=v%VER%&title=Versione%%20%VER%%BETA%"

echo.
echo Versione %VER%
echo.
echo Nella pagina di GitHub che si apre:
echo   1. trascina nel riquadro "Attach binaries" TUTTI E DUE i file della cartella "download":
echo      IU4QRW-RadioStationControl-%VER%-Setup.exe  e  ultima-versione.json
echo   2. per una versione beta controlla che ci sia la spunta "Set as a pre-release";
echo   3. premi "Publish release".
echo Per rendere stabile una beta gia' pubblicata: apri la release, premi la matita, togli la spunta
echo "Set as a pre-release" e premi "Update release". Il file resta lo stesso.
if /i "%~1"=="prova" goto prova

explorer "%QUI%..\download"
start "" "%PAGINA%"
echo.
pause
exit /b 0

:prova
echo.
echo Aprirei: "%PAGINA%"
exit /b 0

:senza_file
echo.
echo Manca l'installer della versione %VER% (o il suo file di versione) nella cartella "download".
echo Crealo prima con "Crea installer.cmd", poi riprova.
if /i not "%~1"=="prova" pause
exit /b 1

:senza_versione
echo.
echo Non riesco a leggere la versione dal file del progetto.
if /i not "%~1"=="prova" pause
exit /b 1
