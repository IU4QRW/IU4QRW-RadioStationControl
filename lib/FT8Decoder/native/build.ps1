<#
  build.ps1 - Compila il decoder FT8 di WSJT-X 3.0.2 in una DLL nativa (ft8wsjtx.dll)
  e lo strumento ft8sim.exe (generatore di WAV FT8 simulati).

  Requisiti: gfortran/gcc MinGW-w64 x86_64 nel PATH (es. WinLibs: winget install BrechtSanders.WinLibs.POSIX.UCRT)

  Uso:  .\build.ps1            (Release: stessi flag di WSJT-X)
        .\build.ps1 -Fast      (senza -fbounds-check, piu' veloce)
        .\build.ps1 -Clean
#>
param([switch]$Fast, [switch]$Clean)
$ErrorActionPreference = 'Continue'   # gli errori dei compilatori si controllano con $LASTEXITCODE

$here = $PSScriptRoot
$lib  = Join-Path $here 'wsjtx\lib'
$capi = Join-Path $here 'capi'
$fftw = Join-Path $here 'fftw\libfftw3f-3.dll'
$bin  = Join-Path $here 'bin'
$obj  = Join-Path $env:TEMP ('ft8decoder-obj' + $(if ($Fast) { '-fast' } else { '' }))   # fuori da Dropbox

if (-not (Get-Command gfortran -ErrorAction SilentlyContinue)) { throw 'gfortran non trovato nel PATH' }
if ($Clean -and (Test-Path $obj)) { Remove-Item -Recurse -Force $obj }
New-Item -ItemType Directory -Force $obj, $bin | Out-Null

# Flag Release di WSJT-X (CMakeLists.txt, GNU Fortran)
$fflags = @('-O3','-funroll-all-loops','-fno-f2c','-fno-second-underscore','-w', "-I$lib", "-I$lib\ft8", "-I$lib\ft4", "-I$lib\fst4", "-J$obj")
if (-not $Fast) { $fflags += '-fbounds-check' } else { $fflags += '-march=x86-64-v3' }
$cflags = @('-O3','-DBIGSYM=1', "-I$lib", "-I$lib\wsprd")

function ObjName([string]$path) { Join-Path $obj (($path.Substring($here.Length + 1)) -replace '[\\/:]', '_' -replace '\.f90$', '.o' -replace '\.c$', '.c.o') }   # q65.f90 e q65.c: oggetti distinti

# File inclusi (non unita' di compilazione) e programmi
$includeOnly = @('ft8_params.f90','ldpc_174_91_c_generator.f90','ldpc_174_91_c_parity.f90','ldpc_174_91_c_colorder.f90','pfx.f90','ft4_params.f90','ft4_testmsg.f90','fst4_params.f90','ldpc_240_101_generator.f90','ldpc_240_101_parity.f90','ldpc_240_74_generator.f90','ldpc_240_74_parity.f90','conv232.f90','constants.f90','jt9sync.f90','jt9com.f90','ldpc_128_90_reordered_parity.f90','ldpc_128_90_generator.f90')
$programs    = @('ft8sim.f90','ft4sim.f90','ft4sim_mult.f90','ft4code.f90','q65sim.f90')
$cIncludeOnly = @('fadengauss.c','fadenlorentz.c','wsprd.c','metric_tables.c')   # inclusi da q65.c e da capi/wspr_capi.c

$fsrc = @(Get-ChildItem $lib -Recurse -Filter *.f90 | Where-Object { $includeOnly -notcontains $_.Name -and $programs -notcontains $_.Name } | ForEach-Object FullName)
$fsrc += Get-ChildItem $capi -Filter *.f90 | ForEach-Object FullName
$csrc  = @(Get-ChildItem $lib -Recurse -Filter *.c | Where-Object { $cIncludeOnly -notcontains $_.Name } | ForEach-Object FullName) + @(Get-ChildItem $capi -Filter *.c | ForEach-Object FullName)

# Compilazione Fortran: i moduli vanno compilati prima di chi li usa -> tentativi ripetuti
$pending = [System.Collections.Generic.List[string]]::new([string[]]$fsrc)
for ($pass = 1; $pending.Count -gt 0; $pass++) {
  $failed = [System.Collections.Generic.List[string]]::new(); $lastErr = $null
  foreach ($f in $pending) {
    $o = ObjName $f
    if ((Test-Path $o) -and (Get-Item $o).LastWriteTime -gt (Get-Item $f).LastWriteTime) { continue }
    $out = & gfortran -c @fflags $f -o $o 2>&1
    if ($LASTEXITCODE -ne 0) { $failed.Add($f); $lastErr = $out }
  }
  if ($failed.Count -eq $pending.Count -or $pass -gt 10) {
    Write-Host "Errore di compilazione in: $($failed -join ', ')" -ForegroundColor Red; $lastErr | Select-Object -First 40; exit 1
  }
  $pending = $failed
}
foreach ($f in $csrc) { & gcc -c @cflags $f -o (ObjName $f); if ($LASTEXITCODE -ne 0) { exit 1 } }

$objs = @(foreach ($f in $fsrc + $csrc) { ObjName $f })

# DLL: runtime gfortran/gcc/quadmath/winpthread linkati staticamente -> dipende solo da libfftw3f-3.dll
& gfortran -shared -o (Join-Path $bin 'ft8wsjtx.dll') @objs $fftw '-static' '-Wl,--no-undefined' '-s'
if ($LASTEXITCODE -ne 0) { exit 1 }

# ft8sim.exe e ft4sim.exe
foreach ($sim in @('ft8\ft8sim', 'ft4\ft4sim', 'qra\q65\q65sim')) {
  & gfortran @fflags (Join-Path $lib "$sim.f90") @objs $fftw '-static' '-s' -o (Join-Path $bin ((Split-Path $sim -Leaf) + '.exe'))
  if ($LASTEXITCODE -ne 0) { exit 1 }
}

Copy-Item $fftw $bin -Force
Write-Host "OK -> $bin" -ForegroundColor Green
Get-ChildItem $bin | Select-Object Name, Length | Format-Table -AutoSize
