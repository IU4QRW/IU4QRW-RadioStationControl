# Compila il firmware della manopola e prepara il pacchetto che il programma carica sul CrowPanel
# (cartella "pacchetto", inclusa nel programma quando lo si compila). Serve solo a chi modifica il
# firmware: richiede Arduino CLI con ESP32 3.3.8 e LovyanGFX 1.3.1 (vedi LEGGIMI.md).
# (Il file contiene solo caratteri ASCII.)
param([string]$Strumenti = 'C:\ESP32-strumenti')
$ErrorActionPreference = 'Stop'

$qui = $PSScriptRoot
$cli = Join-Path $Strumenti 'arduino-cli\arduino-cli.exe'
$configurazione = Join-Path $Strumenti 'arduino-cli.yaml'
if (-not (Test-Path -LiteralPath $cli)) { throw "Non trovo Arduino CLI in $Strumenti." }

# Si compila una copia fuori dal progetto: cosi' il firmware non contiene i percorsi delle cartelle.
$copia = Join-Path $Strumenti 'lavoro\CrowPanelKnob'
$compilati = Join-Path $Strumenti 'compilati'
New-Item -ItemType Directory -Force -Path $copia, $compilati | Out-Null
foreach ($sorgenteFile in 'CrowPanelKnob.ino', 'EncoderDecoder.h', 'StepTouch.h') {
    Copy-Item -LiteralPath (Join-Path $qui "CrowPanelKnob\$sorgenteFile") -Destination $copia -Force
}

$scheda = 'esp32:esp32:esp32s3:USBMode=hwcdc,CDCOnBoot=cdc,FlashSize=16M,PSRAM=opi,FlashMode=qio,PartitionScheme=default'
& $cli compile --fqbn $scheda --build-path $compilati --warnings default --no-color --config-file $configurazione $copia
if ($LASTEXITCODE -ne 0) { throw 'La compilazione del firmware non e'' riuscita.' }

$sorgente = Get-Content -Raw -LiteralPath (Join-Path $copia 'CrowPanelKnob.ino')
if ($sorgente -notmatch '#define FIRMWARE_VERSION "([0-9]+\.[0-9]+\.[0-9]+)"') { throw 'Versione del firmware non trovata.' }
$versione = $Matches[1]

$pacchetto = Join-Path $qui 'pacchetto'
New-Item -ItemType Directory -Force -Path $pacchetto | Out-Null
$parti = @(
    @{ Nome = 'bootloader.bin'; Indirizzo = 0x0;     Origine = (Join-Path $compilati 'CrowPanelKnob.ino.bootloader.bin') },
    @{ Nome = 'partizioni.bin'; Indirizzo = 0x8000;  Origine = (Join-Path $compilati 'CrowPanelKnob.ino.partitions.bin') },
    @{ Nome = 'boot_app0.bin';  Indirizzo = 0xE000;  Origine = (Join-Path $Strumenti 'data\packages\esp32\hardware\esp32\3.3.8\tools\partitions\boot_app0.bin') },
    @{ Nome = 'programma.bin';  Indirizzo = 0x10000; Origine = (Join-Path $compilati 'CrowPanelKnob.ino.bin') }
)
$elenco = @()
foreach ($parte in $parti) {
    $destinazione = Join-Path $pacchetto $parte.Nome
    Copy-Item -LiteralPath $parte.Origine -Destination $destinazione -Force
    $elenco += [ordered]@{
        file      = $parte.Nome
        indirizzo = $parte.Indirizzo
        byte      = (Get-Item -LiteralPath $destinazione).Length
        sha256    = (Get-FileHash -LiteralPath $destinazione -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
$descrizione = [ordered]@{ prodotto = 'CrowPanel 1.28 Rotary - manopola VFO'; versione = $versione; chip = 'ESP32-S3'; flashByte = 16777216; parti = $elenco }
$json = ConvertTo-Json $descrizione -Depth 4
[IO.File]::WriteAllText((Join-Path $pacchetto 'descrizione.json'), $json + "`r`n", (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Pacchetto del firmware $versione pronto in $pacchetto"
