using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Threading;
using DualRigControl.Digital;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Il rotore comandato da Log4OM con i messaggi UDP di PstRotator, con il rotore simulato.</summary>
public static partial class SelfTest
{
    /// <summary>Una porta libera con libera anche la successiva (per le risposte).</summary>
    private static (int Port, UdpClient Answers) FreeUdpPair()
    {
        for (var port = 23040; ; port += 2)
        {
            try
            {
                using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
                return (port, new UdpClient(new IPEndPoint(IPAddress.Loopback, port + 1)));
            }
            catch (SocketException) when (port < 23200) { }
        }
    }

    private static async Task TestLog4OmRotor(Dispatcher dispatcher)
    {
        Report.AppendLine("Rotore comandato da Log4OM (messaggi di PstRotator)");
        var parsed = PstRotatorListener.Parse("<PST><STOP>1</STOP><TRACK>0</TRACK><AZIMUTH>85</AZIMUTH></PST>\0");
        Check(parsed.SequenceEqual(new[] { ("STOP", "1"), ("TRACK", "0"), ("AZIMUTH", "85") }) &&
              PstRotatorListener.Parse("<PST>AZ?</PST>").SequenceEqual(new[] { ("AZ?", "") }) &&
              PstRotatorListener.Parse("<AZIMUTH>85</AZIMUTH>").Count == 0 && PstRotatorListener.Parse("ciao").Count == 0,
            "capisce più comandi in un messaggio e scarta quelli non «PST»");

        var settings = new AppSettings { Devices = new() };
        var device = DeviceCatalog.Create(DeviceKind.Rotator, settings.Devices);
        device.Rotor!.Link = LinkKind.Demo;
        var (port, answers) = FreeUdpPair();
        using var listening = answers;
        using var model = new RotatorViewModel(device, settings, dispatcher);
        Check(!model.Log4Om && model.Log4OmPort == RotatorViewModel.Log4OmDefaultPort && new RotorSettings().Log4OmEnabled == false,
            "di base è spento; porta proposta 12040");
        model.Log4OmPortText = port.ToString();
        await model.ConnectAsync();
        await Until(() => model.RotatorReady, 5000);
        model.Log4Om = true;

        using var program = new UdpClient(AddressFamily.InterNetwork);
        void Send(string message)
        {
            var data = Encoding.ASCII.GetBytes(message);
            program.Send(data, data.Length, new IPEndPoint(IPAddress.Loopback, port));
        }

        Send("<PST><CALLSIGN>IU0AAA</CALLSIGN><AZIMUTH>60</AZIMUTH></PST>");
        var arrived = await Until(() => model.AzimuthText == "60°", 6000);
        Check(model.Log4Om && arrived && model.Log4OmStatus.Contains("vai a 60°", StringComparison.Ordinal),
            "un messaggio di Log4OM porta il rotore alla direzione chiesta");

        Send("<PST>AZ?</PST>");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string answer;
        try { answer = Encoding.ASCII.GetString((await answers.ReceiveAsync(limit.Token)).Buffer); }
        catch (OperationCanceledException) { answer = ""; }
        Check(answer == "AZ:60\r", $"alla richiesta della posizione risponde sulla porta successiva ({answer.TrimEnd()})");

        Send("<PST><AZIMUTH>200</AZIMUTH></PST>");
        var started = await Until(() => model.IsMoving, 3000);
        Send("<PST><STOP>1</STOP></PST>");
        var stopped = await Until(() => !model.IsMoving, 3000);
        await Task.Delay(500);
        Check(started && stopped && model.AzimuthText != "200°", $"STOP da Log4OM ferma il rotore ({model.AzimuthText})");

        model.ParkText = "40";
        model.SetParkCommand.Execute(null);
        Send("<PST><PARK>1</PARK></PST>");
        var parked = await Until(() => model.AzimuthText == "40°", 15000);
        Send("<PST><AZIMUTH>999</AZIMUTH></PST>");
        await Task.Delay(600);
        Check(parked && !model.IsMoving, "PARK va al parcheggio impostato; una direzione impossibile è ignorata");

        using var other = new RotatorViewModel(DeviceCatalog.Create(DeviceKind.Rotator, settings.Devices), settings, dispatcher);
        other.Log4OmPortText = port.ToString();
        other.Log4Om = true;
        Check(!other.Log4Om && other.Log4OmStatus.Contains("già usata", StringComparison.Ordinal),
            "se la porta è occupata lo dice e resta spento");

        model.Log4Om = false;
        Send("<PST><AZIMUTH>90</AZIMUTH></PST>");
        await Task.Delay(700);
        Check(!model.IsMoving && model.AzimuthText == "40°", "spento, non ascolta più");
    }
}
