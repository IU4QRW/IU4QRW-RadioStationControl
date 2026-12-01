using System.Windows.Threading;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove del controllo della modulazione e della «Prova modulazione», con la radio simulata.</summary>
public static partial class SelfTest
{
    private static async Task TestYaesuTransmitAudio(Dispatcher dispatcher)
    {
        Report.AppendLine("FT-991A: modulazione e tono di prova");
        var radio = new SimulatedFt991();
        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Ft991a, settings.Devices);
        device.Yaesu!.Link = LinkKind.Demo;
        using var model = new YaesuViewModel(device, settings, dispatcher) { AudioEnabled = false, DemoRadio = () => radio, ToneTestMs = 5000 };
        await model.ConnectAsync();
        await Until(() => model.IsOnline && model.Frequency > 0, 5000);

        var asked = new List<string>();
        var answer = false;
        model.Confirm = (_, text) => { asked.Add(text); return answer; };
        model.ToneTestCommand.Execute(null);
        await Task.Delay(500);
        Check(asked.Count == 1 && asked[0].Contains("14.200.000", StringComparison.Ordinal) && !radio.Transmitting && !model.IsToneTesting,
            "tono di prova: chiede conferma con frequenza e potenza; annullando non trasmette");

        // Senza uscita verso la radio (stazione senza scheda USB) il programma lo dice.
        answer = true;
        model.ToneTestCommand.Execute(null);
        var started = await Until(() => radio.Transmitting, 2000);
        await Task.Delay(1900);
        var noOutput = model.TxAudioHint.Contains("non ha l'audio verso la radio", StringComparison.Ordinal);
        var ended = await Until(() => !radio.Transmitting && !model.IsTransmitting && !model.IsToneTesting, 5000);
        Check(started && noOutput && ended, "se la stazione non ha l'uscita verso la radio lo dice, e la prova finisce da sola");

        var blocks = 0;
        var peak = 0;
        var share = model.LocalShare!;
        share.TransmitOutputName = "Altoparlanti (USB Audio CODEC )";
        share.TransmitAudio += pcm =>
        {
            Interlocked.Increment(ref blocks);
            for (var i = 0; i + 1 < pcm.Length; i += 2)
                peak = Math.Max(peak, Math.Abs((int)(short)(pcm[i] | pcm[i + 1] << 8)));
        };
        await Task.Delay(700);
        model.ToneTestCommand.Execute(null);
        await Task.Delay(1700);
        var silentBlocks = blocks;
        var silentPeak = peak;
        var firstHint = model.TxAudioHint;
        await Task.Delay(2200);
        var secondHint = model.TxAudioHint;
        var live = model.TxAudioLevel;
        ended = await Until(() => !model.IsTransmitting && !model.IsToneTesting, 3000);
        await Task.Delay(700);
        var level = peak * 100 / short.MaxValue;
        Check(silentBlocks > 50 && silentPeak == 0 && firstHint.StartsWith("FASE 1 di 2", StringComparison.Ordinal),
            $"prima metà della prova: alla radio arriva solo silenzio ({silentBlocks} blocchi, picco {silentPeak})");
        Check(ended && blocks is >= 200 and <= 270 && level is >= 27 and <= 33,
            $"poi il tono, per la durata prevista ({blocks} blocchi da 20 ms in tutto, picco {level}%)");
        Check(live is > 0.2 and < 0.4 && secondHint.StartsWith("FASE 2 di 2", StringComparison.Ordinal) &&
              secondHint.Contains("«Altoparlanti (USB Audio CODEC )»", StringComparison.Ordinal) &&
              model.TxAudioHint.StartsWith("Ultima trasmissione. Il tono è arrivato", StringComparison.Ordinal) &&
              model.TxAudioHint.Contains("silenzio e poi tono", StringComparison.Ordinal) &&
              model.TxAudioHint.Contains("PTT: comando CAT", StringComparison.Ordinal) && model.TxAudioHint.Contains("Menu radio SSB", StringComparison.Ordinal),
            "dice l'uscita usata, il PTT, il menu letto e come leggere il risultato della prova");

        share.TransmitOutputName = "Altoparlanti (Realtek High Def";
        await Task.Delay(500);
        model.SetTransmit(true);
        await Task.Delay(900);
        var wrongOutput = model.TxAudioHint;
        model.SetTransmit(false);
        await Until(() => !radio.Transmitting, 2000);
        await Task.Delay(500);
        Check(wrongOutput.StartsWith("ATTENZIONE", StringComparison.Ordinal) && wrongOutput.Contains("Realtek", StringComparison.Ordinal),
            "se l'uscita della stazione non è la scheda USB della radio lo segnala");
        share.TransmitOutputName = "Altoparlanti (USB Audio CODEC )";

        answer = false;
        model.SetFrequency(26_965_000);
        await Task.Delay(500);
        model.ToneTestCommand.Execute(null);
        var outsideAsked = asked[^1];
        model.SetFrequency(14_200_000);
        await Task.Delay(1500);
        model.ToneTestCommand.Execute(null);
        Check(outsideAsked.Contains("fuori dalle bande", StringComparison.Ordinal) && !asked[^1].Contains("fuori dalle bande", StringComparison.Ordinal),
            "la conferma avverte se la frequenza è fuori dalle bande radioamatoriali");
        answer = true;

        model.ToneTestCommand.Execute(null);
        await Until(() => radio.Transmitting, 2000);
        await Task.Delay(400);
        model.StopAll();
        var stopped = await Until(() => !radio.Transmitting && !model.IsToneTesting, 2000);
        await Task.Delay(300);
        var after = blocks;
        await Task.Delay(500);
        Check(stopped && blocks == after, "STOP TX ferma subito il tono e la trasmissione");

        model.ModeCommand.Execute(model.Modes.First(m => (char)m.Value == '3'));
        await Until(() => model.ModeBadge.StartsWith("CW", StringComparison.Ordinal), 3000);
        var questions = asked.Count;
        model.ToneTestCommand.Execute(null);
        await Task.Delay(500);
        Check(asked.Count == questions && !radio.Transmitting, "in CW il tono di prova non parte");
    }
}
