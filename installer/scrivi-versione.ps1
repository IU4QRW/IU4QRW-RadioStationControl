# Scrive download\ultima-versione.json: e' il file che il programma legge su GitHub per sapere se c'e' una
# versione nuova. Contiene numero, nome, dimensione e impronta SHA-256 dell'installer, e le novita' scritte
# in "installer\novita.it.txt" e "installer\novita.en.txt". Lo avvia "Crea installer.cmd".
# (Il file dello script contiene solo caratteri ASCII.)
param([Parameter(Mandatory = $true)][string]$Versione)
$ErrorActionPreference = 'Stop'

$radice = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$nome = "IU4QRW-RadioStationControl-$Versione-Setup.exe"
$installer = Join-Path $radice "download\$nome"
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw "Manca $installer" }

function Get-Novita([string]$file) {
    $percorso = Join-Path $PSScriptRoot $file
    if (-not (Test-Path -LiteralPath $percorso)) { return '' }
    return ([IO.File]::ReadAllText($percorso, [Text.Encoding]::UTF8)).Trim()
}

$dati = [ordered]@{
    version = $Versione
    file    = $nome
    size    = (Get-Item -LiteralPath $installer).Length
    sha256  = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
    notes   = [ordered]@{ it = (Get-Novita 'novita.it.txt'); en = (Get-Novita 'novita.en.txt') }
}
$testo = ($dati | ConvertTo-Json -Depth 4) + "`n"
[IO.File]::WriteAllText((Join-Path $radice 'download\ultima-versione.json'), $testo, (New-Object Text.UTF8Encoding($false)))
Write-Host "Scritto download\ultima-versione.json per la versione $Versione."
