using System.Collections.ObjectModel;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Windows.Threading;
using DualRigControl.Audio;
using DualRigControl.Civ;
using DualRigControl.Digital;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Modi digitali: il pulsante dei cavi virtuali (con schede finte) e il server TCI (con un programma finto).</summary>
public static partial class SelfTest
{
    private sealed class FakeAudioPanel : IDigitalAudio
    {
        public ObservableCollection<AudioDevice> AudioOutputs { get; } = new() { new("Altoparlanti", 0) };
        public ObservableCollection<AudioDevice> AudioInputs { get; } = new() { new("Microfono", 0) };
        public void RefreshAudioDevices() { }
        public AudioDevice? SelectedAudioOutput { get; set; }
        public AudioDevice? SelectedAudioInput { get; set; }
        public bool RxMuted { get; set; }
        public bool AutoMuteUnselected { get; set; }
        public bool UseRadioAudio { get; set; }
        public double MicrophoneBoost { get; set; } = 100;
    }

    private sealed class TciTestClient : IDisposable
    {
        private readonly ClientWebSocket _socket = new();
        private readonly List<string> _texts = new();
        private readonly List<byte[]> _blocks = new();
        private readonly CancellationTokenSource _stop = new();

        public async Task<bool> ConnectAsync(int port, string? origin = null)
        {
            if (origin != null) _socket.Options.SetRequestHeader("Origin", origin);
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), limit.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or System.Net.Http.HttpRequestException)
            {
                return false;
            }
            _ = Task.Run(ReceiveAsync);
            return true;
        }

        private async Task ReceiveAsync()
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            try
            {
                while (_socket.State == WebSocketState.Open)
                {
                    var result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), _stop.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                    if (!result.EndOfMessage) continue;
                    var data = message.ToArray();
                    message.SetLength(0);
                    lock (_texts)
                    {
                        if (result.MessageType == WebSocketMessageType.Text) _texts.Add(Encoding.UTF8.GetString(data));
                        else _blocks.Add(data);
                    }
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }

        public Task Send(string command) =>
            _socket.SendAsync(Encoding.UTF8.GetBytes(command), WebSocketMessageType.Text, true, _stop.Token);

        public Task Send(byte[] block) => _socket.SendAsync(block, WebSocketMessageType.Binary, true, _stop.Token);

        public bool Has(string text) { lock (_texts) return _texts.Contains(text); }
        public int Count(string text) { lock (_texts) return _texts.Count(t => t == text); }
        public byte[]? Block(int type) { lock (_texts) return _blocks.LastOrDefault(b => TciStream.Parse(b)?.Type == type); }
        public void Drop() => _socket.Abort();

        public void Dispose()
        {
            _stop.Cancel();
            _socket.Dispose();
        }
    }

    private static async Task TestDigitalModes(Dispatcher dispatcher)
    {
        Report.AppendLine("Modi digitali e TCI");
        var app = new AppSettings { Devices = new() };
        var settings = new RadioSettings { Port = "" };
        using var radio = new RadioViewModel(RadioProfile.Ic7300(), settings, app, dispatcher) { AudioEnabled = false };

        // Cavi virtuali con schede finte.
        var panel = new FakeAudioPanel { RxMuted = true, AutoMuteUnselected = true, UseRadioAudio = true, MicrophoneBoost = 140 };
        panel.SelectedAudioOutput = panel.AudioOutputs[0];
        panel.SelectedAudioInput = panel.AudioInputs[0];
        var digitalSettings = new DigitalSettings();
        using (var control = new DigitalControl(panel, radio, digitalSettings, 40009, dispatcher) { DefaultDevices = () => new[] { "Altoparlanti" } })
        {
            control.IsDigital = true;
            var missing = !control.IsDigital && control.Status.Contains("VB-CABLE", StringComparison.Ordinal) && panel.RxMuted;
            panel.AudioOutputs.Add(new AudioDevice("CABLE-A Input (VB-Audio Cable A", 1));
            panel.AudioInputs.Add(new AudioDevice("CABLE-B Output (VB-Audio Cable ", 1));
            control.IsDigital = true;
            var on = control.IsDigital && panel.SelectedAudioOutput!.Name.StartsWith("CABLE-A", StringComparison.Ordinal) &&
                     panel.SelectedAudioInput!.Name.StartsWith("CABLE-B", StringComparison.Ordinal) && !panel.RxMuted && !panel.AutoMuteUnselected &&
                     !panel.UseRadioAudio && panel.MicrophoneBoost == 100 && digitalSettings.CablesOn && !control.Status.Contains("Attenzione", StringComparison.Ordinal);
            control.IsDigital = false;
            var back = panel.SelectedAudioOutput!.Name == "Altoparlanti" && panel.SelectedAudioInput!.Name == "Microfono" && panel.RxMuted &&
                       panel.AutoMuteUnselected && panel.UseRadioAudio && panel.MicrophoneBoost == 140 && digitalSettings.Previous == null;
            control.DefaultDevices = () => new[] { "CABLE-A Input (VB-Audio Cable A)" };
            control.IsDigital = true;
            var warned = control.Status.Contains("Attenzione", StringComparison.Ordinal);
            control.IsDigital = false;
            Check(missing && on, "«Modi digitali»: senza cavi lo dice; con i cavi sceglie CABLE-A e CABLE-B e toglie muto, auto-muto e audio radio");
            Check(back && warned, "spegnendolo rimette com'era; avvisa se Windows ha un cavo virtuale come scheda predefinita");
        }

        // Blocchi audio TCI in tutti i formati.
        var values = new[] { 0f, 0.5f, -0.5f, 1f };
        var roundTrip = new[] { TciStream.Int16, TciStream.Int24, TciStream.Int32, TciStream.Float32 }.All(format =>
        {
            var block = TciStream.Build(new TciStream.Header(0, 48000, format, 4, TciStream.TxAudio, 2, 7), values);
            var header = TciStream.Parse(block)!.Value;
            var mono = TciStream.Mono(block, header);
            return header is { SampleRate: 48000, Length: 4, Type: 2, Channels: 2, Count: 7 } && mono.Length == 2 &&
                   Math.Abs(mono[0] - 0.25f) < 0.001f && Math.Abs(mono[1] - 0.25f) < 0.001f;
        });
        Check(roundTrip, "TCI: blocchi audio con intestazione di 64 byte nei quattro formati");

        // Server e programma finto.
        radio.Connect();
        var online = await Until(() => radio.IsOnline, 8000);
        radio.TestAudioRate = 48000;
        using var server = new TciServer(radio, dispatcher);
        server.Start(0);
        using var client = new TciTestClient();
        var connected = await client.ConnectAsync(server.Port);
        var ready = await Until(() => client.Has("ready;"), 5000);
        Check(online && connected && ready && client.Has("protocol:ExpertSDR3,1.9;") && client.Has("trx_count:1;") &&
              client.Has($"vfo:0,0,{radio.Frequency};") && client.Has("modulation:0,digu;"),
            $"TCI: il programma si collega e riceve lo stato (porta {server.Port})");

        await client.Send("vfo:0,0,14080000;modulation:0,digl;");
        var tuned = await Until(() => radio.Frequency == 14_080_000 && radio.ModeName == "LSB" && radio.DataMode, 4000);
        await client.Send("modulation:0,digu;");
        var digu = await Until(() => radio.ModeName == "USB" && radio.DataMode, 4000);
        radio.Tune(14_090_000);
        var told = await Until(() => client.Has("vfo:0,0,14090000;"), 4000);
        Check(tuned && digu && told, "TCI: frequenza e modo (DIGU/DIGL) dal programma, e i cambi fatti qui arrivano al programma");

        radio.Cat.CatAllowPtt = false;
        await client.Send("trx:0,true,tci;");
        var refused = await Until(() => client.Has("trx:0,false;"), 3000) && !radio.IsTransmitting;
        radio.Cat.CatAllowPtt = true;
        await client.Send("trx:0,true,tci;");
        var keyed = await Until(() => radio.IsTransmitting, 4000);
        var chrono = await Until(() => client.Block(TciStream.TxChrono) != null, 3000);
        var asked = TciStream.Parse(client.Block(TciStream.TxChrono) ?? new byte[64]);
        var tone = Enumerable.Range(0, 2048).Select(i => 0.3f * MathF.Sin(i / 2 * 0.2f)).ToArray();
        await client.Send(TciStream.Build(new TciStream.Header(0, 48000, TciStream.Float32, 2048, TciStream.TxAudio, 2, 0), tone));
        var audioToRadio = await Until(() => radio.ProgramAudioSent >= 960 * 2, 3000) && !radio.IsMicrophoneLive;
        await client.Send("trx:0,false;");
        var released = await Until(() => !radio.IsTransmitting, 4000);
        Check(refused, "TCI: senza «PTT dai programmi» non trasmette");
        Check(keyed && chrono && asked is { Length: 2048, Channels: 2, SampleRate: 48000 } && audioToRadio && released,
            "TCI: in trasmissione chiede l'audio al programma (TX_CHRONO), lo manda alla radio e torna in ricezione");

        // Come JTDX e WSJT-X Improved: canali non scritti e blocco lungo il doppio del dichiarato.
        await client.Send("trx:0,true,tci;");
        var keyedAgain = await Until(() => radio.IsTransmitting, 4000);
        var sentBefore = radio.ProgramAudioSent;
        var padded = new float[4096];
        tone.CopyTo(padded, 0);
        for (var i = 0; i < 10; i++)
            await client.Send(TciStream.Build(new TciStream.Header(0, 48000, TciStream.Float32, 2048, TciStream.TxAudio, 0, i), padded));
        await Until(() => radio.ProgramAudioSent - sentBefore >= 18_000, 3000);
        await Task.Delay(300);
        var asStereo = radio.ProgramAudioSent - sentBefore;
        await client.Send("trx:0,false;");
        var releasedAgain = await Until(() => !radio.IsTransmitting, 4000);
        Check(keyedAgain && asStereo is >= 18_000 and <= 20_500 && releasedAgain,
            $"TCI: l'audio di JTDX / WSJT-X Improved (canali non scritti) arriva alla velocità giusta ({asStereo} byte per 10 blocchi)");

        // Trasmissione di un programma senza potenza in uscita (qui con la potenza a zero): lo deve dire.
        var normalPower = radio.RfPower.Value;
        radio.RfPower.Value = 0;
        await Task.Delay(400);
        await client.Send("trx:0,true,tci;");
        var silentKeyed = await Until(() => radio.IsTransmitting, 4000);
        await Task.Delay(3500);
        await client.Send("trx:0,false;");
        var explained = await Until(() => radio.Status.Contains("non ha dato potenza", StringComparison.Ordinal), 4000);
        radio.RfPower.Value = normalPower;
        Check(silentKeyed && explained, $"TCI: se la radio trasmette senza potenza dice che cosa controllare ({radio.Status})");

        await client.Send("trx:0,true,tci;");
        var again = await Until(() => radio.IsTransmitting, 4000);
        radio.StopAll();
        var stopped = await Until(() => !radio.IsTransmitting, 4000) && radio.IsCatPttSuspended;
        var before = client.Count("trx:0,false;");
        await client.Send("trx:0,true,tci;");
        var blocked = await Until(() => client.Count("trx:0,false;") > before, 3000) && !radio.IsTransmitting;
        radio.ResumeCatPttCommand.Execute(null);
        Check(again && stopped && blocked, "TCI: STOP TX ferma la trasmissione del programma e la blocca finché non si riattiva");

        await client.Send("audio_start:0;");
        await Until(() => client.Has("audio_start:0;"), 3000);
        var pcm = new byte[4096];
        for (var i = 0; i < 6; i++) radio.OfferProgramAudio(pcm, 48000);
        var heard = await Until(() => client.Block(TciStream.RxAudio) != null, 3000);
        var rx = TciStream.Parse(client.Block(TciStream.RxAudio) ?? new byte[64]);
        Check(heard && rx is { SampleRate: 48000, Channels: 2, Length: 2048, Format: TciStream.Float32 },
            "TCI: l'audio ricevuto dalla radio arriva al programma");

        await client.Send("trx:0,true,tci;");
        var last = await Until(() => radio.IsTransmitting, 4000);
        client.Drop();
        var backToReceive = await Until(() => !radio.IsTransmitting, 5000);
        using var page = new TciTestClient();
        var rejected = !await page.ConnectAsync(server.Port, "http://sito.example");
        Check(last && backToReceive && rejected, "TCI: se il programma si scollega la radio torna in ricezione; le pagine web sono rifiutate");
        radio.Disconnect();
        Check(!new DigitalSettings().CablesOn && !new DigitalSettings().TciEnabled && radio.Digital.TciPort == 40002,
            "modi digitali di base spenti; porta TCI proposta 40002 per IC-7300");
    }
}
