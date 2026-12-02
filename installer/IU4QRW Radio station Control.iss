; Installer di Windows per IU4QRW Radio station Control (Inno Setup 7, va bene anche il 6.3 o successivo).
; Il modo più semplice di usarlo è il doppio clic su "Crea installer.cmd", che prima prepara il
; programma nella cartella "publish" (con .NET incluso) e poi compila questo file.
; La versione si cambia in ..\IU4QRW-RadioStationControl.csproj: qui viene letta dal programma preparato.

#define AppName "IU4QRW Radio station Control"
#define AppExe "IU4QRW Radio station Control.exe"
#define AppPublisher "IU4QRW"
#define Programma "publish"

#if !FileExists(AddBackslash(SourcePath) + Programma + "\" + AppExe)
  #error Manca il programma preparato: usa il file "Crea installer.cmd".
#endif

#define Maggiore
#define Minore
#define Revisione
#define Compilazione
#expr GetVersionComponents(AddBackslash(SourcePath) + Programma + "\" + AppExe, Maggiore, Minore, Revisione, Compilazione)
#define AppVersion Str(Maggiore) + "." + Str(Minore) + "." + Str(Revisione)

[Setup]
; AppId non va mai cambiato: è ciò che permette a una versione nuova di aggiornare quella installata.
AppId={{D8CABBE9-7ABA-4AC6-8774-54424B232F90}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; Di base l'installazione è «solo per te» (cartella dell'utente, senza amministratore): così il programma si
; aggiorna da solo, in silenzio, anche nella stazione remota senza nessuno davanti allo schermo. Chi lo vuole per
; tutti gli utenti può sceglierlo all'avvio dell'installer (finestra «Solo per me / Per tutti gli utenti», o
; /ALLUSERS dalla riga di comando): allora serve l'amministratore, anche per ogni aggiornamento. Un'installazione
; già fatta per tutti gli utenti si aggiorna com'era (UsePreviousPrivileges, di base attivo).
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline dialog

OutputDir=output
OutputBaseFilename=IU4QRW-RadioStationControl-{#AppVersion}-Setup
Compression=lzma2/max
SolidCompression=yes

SetupIconFile=..\src\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
VersionInfoVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription=Installazione di {#AppName}
VersionInfoProductName={#AppName}
; L'italiano è la lingua proposta; all'avvio dell'installazione si può scegliere l'inglese.
ShowLanguageDialog=yes
LanguageDetectionMethod=none

; Se il programma è aperto durante un aggiornamento, l'installer chiede di chiuderlo.
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"; InfoBeforeFile: "Informazioni.rtf"
Name: "english"; MessagesFile: "compiler:Default.isl"; InfoBeforeFile: "Information.rtf"

[CustomMessages]
italian.AvvioStazione=Apri la Stazione remota all'accesso a Windows (solo sul PC a cui sono collegati gli apparati)
english.AvvioStazione=Open the Remote station at Windows sign-in (only on the PC the equipment is connected to)
italian.StazioneRemota=Stazione remota
english.StazioneRemota=Remote station
italian.Manuale=Manuale utente
english.Manuale=User manual
italian.FileManuale=manuale-it.html
english.FileManuale=manual-en.html
italian.MancaCom0com=Nota: com0com non è installato. Serve solo per creare le porte CAT virtuali.
english.MancaCom0com=Note: com0com is not installed. It is only needed to create virtual CAT ports.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "avviostazione"; Description: "{cm:AvvioStazione}"; GroupDescription: "{cm:StazioneRemota}:"; Flags: unchecked

[InstallDelete]
; Il collegamento del menu Start ha cambiato nome rispetto alle versioni 1.1 e 1.2.
Type: files; Name: "{group}\Stazione remota (FT-991A e rotore).lnk"

[Files]
; Tutto ciò che "dotnet publish" ha preparato. I dati dell'utente (impostazioni, memorie e registri in
; %AppData%\DualRigControl) non fanno parte del pacchetto e la disinstallazione non li tocca.
; com0com non è incluso: è un driver di terzi, da installare a parte.
Source: "{#Programma}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: recursesubdirs createallsubdirs ignoreversion
; La licenza del progetto, quelle dei componenti di terzi e quelle del firmware della manopola CrowPanel.
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\LICENZA.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\licenze\*"; DestDir: "{app}\licenze"; Flags: ignoreversion
Source: "..\firmware\LICENZE.txt"; DestDir: "{app}\licenze"; DestName: "Licenze firmware manopola.txt"; Flags: ignoreversion
; Il manuale utente, che il programma apre con il pulsante «Manuale» o con F1.
Source: "..\manuale\*"; DestDir: "{app}\manuale"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon
; La stazione remota è lo stesso programma, aperto con l'opzione --stazione.
Name: "{group}\{cm:StazioneRemota}"; Filename: "{app}\{#AppExe}"; Parameters: "--stazione"; WorkingDir: "{app}"
Name: "{group}\{cm:Manuale}"; Filename: "{app}\manuale\{cm:FileManuale}"
Name: "{autostartup}\IU4QRW Stazione remota"; Filename: "{app}\{#AppExe}"; Parameters: "--stazione --ridotta"; WorkingDir: "{app}"; Tasks: avviostazione

[Run]
; «Avvia il programma» alla fine: parte con l'utente normale, anche se l'installazione è per tutti gli utenti.
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; Aggiornamento chiesto dal programma (/RIAVVIA=…): lo riapre com'era, con l'utente normale.
Filename: "{app}\{#AppExe}"; Parameters: "{param:RIAVVIA|}"; WorkingDir: "{app}"; Flags: nowait runasoriginaluser; Check: DaRiaprire

[Code]
function DaRiaprire: Boolean;
begin
  Result := ExpandConstant('{param:RIAVVIA|}') <> '';
end;

{ Il programma che chiede l'aggiornamento aspetta questo file: vuol dire che Windows ha dato il consenso. }
function InitializeSetup: Boolean;
var
  Segnale: String;
begin
  Segnale := ExpandConstant('{param:AGGIORNA|}');
  if Segnale <> '' then
    SaveStringToFile(Segnale, 'ok', False);
  Result := True;
end;

{ Poi il programma si chiude per bene (radio in ricezione, rotori fermi): qui lo si aspetta, fino a 90 s. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Giro: Integer;
begin
  if ExpandConstant('{param:AGGIORNA|}') <> '' then
  begin
    Giro := 0;
    while CheckForMutexes('IU4QRW-RadioStationControl-InEsecuzione') and (Giro < 900) do
    begin
      Sleep(100);
      Giro := Giro + 1;
    end;
    if CheckForMutexes('IU4QRW-RadioStationControl-InEsecuzione') then
      Result := 'Il programma è ancora aperto: aggiornamento non eseguito. / The program is still open: not updated.';
  end;
end;

function Com0comPresente: Boolean;
begin
  Result := FileExists(ExpandConstant('{commonpf32}\com0com\setupc.exe')) or
            FileExists(ExpandConstant('{commonpf64}\com0com\setupc.exe'));
end;

{ Nell'ultima pagina avvisa se manca com0com, che serve solo per le porte CAT virtuali. }
procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and not Com0comPresente then
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 +
      CustomMessage('MancaCom0com');
end;
