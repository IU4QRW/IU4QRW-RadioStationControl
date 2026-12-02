using DualRigControl.Localization;
using DualRigControl.Net;
using DualRigControl.Remote;
using NAudio;

namespace DualRigControl.Audio;

/// <summary>
/// L'audio di una radio Icom collegata con il cavo USB: la scheda audio «USB Audio CODEC» che la radio mostra a
/// Windows. Ciò che la radio riceve arriva dal suo ingresso (e va agli altoparlanti del PC); la voce dal microfono
/// del PC esce verso la radio dalla sua uscita, solo mentre si trasmette da qui. Stessa interfaccia dell'audio in rete.
/// </summary>
public sealed class UsbRadioAudio : IRadioAudioTransport, IDisposable
{
    private readonly RadioAudio _codec;

    private UsbRadioAudio(RadioAudio codec) => _codec = codec;

    public int AudioSampleRate => IcomPackets.SampleRate;
    public event Action<byte[]>? RadioAudioReceived;

    /// <summary>Ciò che il microfono del PC manda alla radio: esce dalla scheda USB della radio.</summary>
    public void SendRadioAudio(byte[] pcm) => _codec.Play(pcm);

    /// <summary>Livello dell'audio che la radio manda al PC (1 = invariato).</summary>
    public float FromRadio { set => _codec.MicrophoneGain = value; }
    /// <summary>Livello dell'audio che il PC manda alla radio (0…1).</summary>
    public float ToRadio { set => _codec.Volume = value; }

    /// <summary>Null se l'audio non parte; il motivo è in <paramref name="problem"/>.</summary>
    public static UsbRadioAudio? Start(AudioDevice? input, AudioDevice? output, int fromLevel, int toLevel, out string problem)
    {
        if (input == null || output == null)
        {
            problem = L.T("Scegli le due schede audio USB della radio.");
            return null;
        }
        var codec = new RadioAudio(IcomPackets.SampleRate) { MicrophoneGain = fromLevel / 100f, Volume = toLevel / 100f };
        var usb = new UsbRadioAudio(codec);
        codec.MicrophoneData += pcm => usb.RadioAudioReceived?.Invoke(pcm);
        try
        {
            codec.StartPlayback(output.Number);
            codec.SetMicrophone(true, input.Number);
        }
        catch (Exception ex) when (ex is MmException or InvalidOperationException)
        {
            codec.Dispose();
            problem = ex.Message;
            return null;
        }
        problem = "";
        return usb;
    }

    public void Dispose() => _codec.Dispose();
}
