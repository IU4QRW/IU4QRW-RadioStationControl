# Componenti di terzi / Third-party components

Ogni componente resta sotto la propria licenza (per il materiale del progetto, GPL 3.0, vedi
[`LICENZA.md`](LICENZA.md)). *Each component keeps its own license; the project's own material is under the
GPL 3.0.*

I testi completi sono nella cartella [`licenze`](licenze/) (installata insieme al programma). *Full license texts
are in the `licenze` folder, installed with the program.*

## Nel programma per Windows / In the Windows program

| Componente / Component | Licenza / License | Testo / Text |
|---|---|---|
| .NET 10 runtime, WPF, Windows Forms — © .NET Foundation and Contributors | MIT | sotto / below; `licenze/NET-ThirdPartyNotices.txt` |
| File Windows di .NET: `PresentationNative_cor3.dll`, `wpfgfx_cor3.dll`, `vcruntime140_cor3.dll` — © Microsoft | Microsoft .NET Library License | `licenze/Microsoft-NET-Library-License.txt` |
| `D3DCompiler_47_cor3.dll` — © Microsoft | Windows SDK License | <https://learn.microsoft.com/legal/windows-sdk/license> |
| System.IO.Ports 10.0.0 — © Microsoft Corporation | MIT | sotto / below |
| NAudio.Core, NAudio.WinMM e NAudio.Wasapi 2.2.1 — © Mark Heath 2023 | MIT | sotto / below |
| FT8Decoder (`lib/FT8Decoder`, con i sorgenti): decodifica e codifica FT8, FT4 e altri modi in C#, e il sottoinsieme non modificato dei sorgenti Fortran di WSJT-X 3.0.2 (`native/wsjtx`) — © Joe Taylor K1JT e il gruppo di sviluppo di WSJT-X | GPL 3.0 | `LICENSE` |
| FFTW 3 (`lib/FT8Decoder/native/fftw/libfftw3f-3.dll`, la stessa di WSJT-X) — © Matteo Frigo e Massachusetts Institute of Technology | GPL 2 o successiva / or later | <https://www.fftw.org/> |

I file di Microsoft elencati sopra si possono usare solo alle condizioni di Microsoft: non vanno modificati né
distribuiti da soli. *The Microsoft files listed above may only be used under Microsoft's terms: they must not be
modified or redistributed on their own.* (Elenco / list:
<https://github.com/dotnet/core/blob/main/license-information-windows.md>)

L'installer è creato con **Inno Setup** © Jordan Russell, Martijn Laan (licenza Inno Setup,
<https://jrsoftware.org/files/is/license.txt>). *The installer is built with Inno Setup.*

## Nell'app Android / In the Android app

| Componente / Component | Licenza / License | Testo / Text |
|---|---|---|
| .NET 10 runtime (Mono) e .NET for Android — © .NET Foundation and Contributors | MIT | sotto / below; `licenze/NET-ThirdPartyNotices.txt` |
| System.IO.Ports 10.0.0, System.Security.Cryptography.ProtectedData 10.0.0 — © Microsoft Corporation | MIT | sotto / below |

## Dati / Data

| Dati / Data | Licenza / License |
|---|---|
| Natural Earth 1:50m, confini degli stati (`src/Assets/mondo-mappa.gz`, semplificati) — <https://www.naturalearthdata.com/> | Pubblico dominio / Public domain |
| Prefissi DXCC dei nominativi, `cty.dat` (`src/Digital/cty.dat`) — Jim Reisert AD1C, <https://www.country-files.com/> | Libero uso / Free to use |

## Nel firmware della manopola CrowPanel / In the CrowPanel knob firmware

| Componente / Component | Licenza / License | Testo / Text |
|---|---|---|
| Arduino core per ESP32 3.3.8 — Espressif Systems | GNU LGPL 2.1 | `licenze/LGPL-2.1.txt` |
| ESP-IDF (incluso nel core) — Espressif Systems | Apache 2.0 | `licenze/Apache-2.0.txt` |
| LovyanGFX 1.3.1 (con parti di Adafruit e TFT_eSPI) | FreeBSD, BSD, MIT | `firmware/LICENZE.txt` |

Il firmware usa la libreria Arduino core per ESP32, coperta dalla LGPL 2.1. Il sorgente del firmware
(`firmware/CrowPanelKnob`) e le istruzioni per ricompilarlo con una versione modificata della libreria
(`firmware/LEGGIMI.md`) fanno parte del progetto; il sorgente della libreria, versione 3.3.8, è su
<https://github.com/espressif/arduino-esp32/tree/3.3.8>. *The firmware uses the LGPL 2.1 Arduino core for ESP32.
The firmware source and rebuild instructions are part of this project; the library source is at the address
above.*

## Programmi non inclusi / Not included

com0com (porte COM virtuali / virtual COM ports), driver USB di Icom e Yaesu: si installano a parte, con le loro
licenze. *Installed separately, under their own licenses.*

## MIT License

Vale per i componenti indicati come MIT, ciascuno con il proprio copyright.
*Applies to the components marked MIT, each with its own copyright notice.*

```
Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and
to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of
the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO
THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF
CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
IN THE SOFTWARE.
```
