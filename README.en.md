# IU4QRW Radio station Control

**Italiano:** [README.md](README.md)

One window for the equipment of an amateur radio station (Windows 10/11 64-bit, C#, WPF): **IC-9700**,
**IC-7300MK2**, **IC-7300**, **IC-705**, **Yaesu FT-991A**, **Ultrabeam** antenna and **rotator**, also at a **remote site**
over a VPN (several users at once, full or receive-only access), with CAT ports for Log4OM, WSJT-X and other programs and an optional CrowPanel VFO knob. Italian
and English.

> ⚠️ The program can put a radio on the air and move antennas. Many features have been tested only with
> **simulated** equipment: listen first, then test at minimum power into a dummy load with the radio's transmit
> time limit on, and watch the antenna and rotator.

## Download

Get the `…-Setup.exe` file from the **[Releases](../../releases)** page. Releases marked **Pre-release** are
**beta** (new, not yet verified); the others are **stable**. By default the program only looks for **stable**
versions and just tells you; the **ⓘ Program** window lets you include betas and choose automatic download or
installation. The installer is not code-signed. .NET is included.

## Manual

The **user manual** with **release notes** opens from the program (**? Manual** button or **F1**). It is also in
[`manuale/manual-en.html`](manuale/manual-en.html) (download it and open it in a browser).

## Build

Open `IU4QRW-RadioStationControl.slnx` in Visual Studio 2026 (.NET 10 desktop workload) and press F5. For the
installer install Inno Setup and run `installer\Crea installer.cmd`; publish with
`installer\Pubblica installer su GitHub.cmd` (attach the installer and `ultima-versione.json`; “Set as a
pre-release” means beta, unticking it later makes the same file stable).

Self-test with simulated equipment: `"IU4QRW Radio station Control.exe" --selftest report.txt`. `--lingua en`
opens the program in English. English texts are in `src/Localization/en.json`; check them with
`dotnet run --project strumenti\Traduzioni -- verifica .`.

## License

Copyright © 2026 IU4QRW. Free software under the **GNU General Public License version 3**
([LICENSE](LICENSE)), with an additional permission for the .NET files ([LICENZA.md](LICENZA.md)). **No
warranty and no liability for its use** (you are responsible for your own station: see [LICENZA.md](LICENZA.md)). Third-party components keep their own licenses
([THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), `licenze` folder). Icom, Yaesu, Ultrabeam and other names
are trademarks of their owners; this project is not affiliated with or endorsed by them.
