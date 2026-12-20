using Ft8Decoder.Radio;

/// <summary>
/// Prova di IcomCiv contro una radio Icom simulata: eco dei comandi, trame transceive
/// spontanee, collisioni FC, byte spuri, risposte spezzate in piu' letture, NG e silenzi.
/// </summary>
internal static class CatTest
{
    /// <summary>IC-7300MK2 simulato sul bus CI-V.</summary>
    private sealed class FakeIcom(Random rng, byte address) : ICivTransport
    {
        private readonly Queue<byte> _out = new();
        public long Freq = 14_074_000;
        public byte Mode = 0x01, Filter = 1, Data, DataMod = 5;   // DATA MOD = LAN
        public bool Ptt, Echo = true, Noise = true;
        public int DropNext;          // risposte da non dare (radio che perde una trama)
        public bool RejectAll;
        public int Writes, PttOn, PttOff;
        public bool Disposed;

        public void Write(ReadOnlySpan<byte> data)
        {
            Writes++;
            if (Echo) Enqueue(data);
            if (Noise && rng.Next(3) == 0) Enqueue([0xFE, 0xFE, 0x00, address, 0x00, 0x00, 0x40, 0x07, 0x14, 0x00, 0xFD]); // transceive
            if (Noise && rng.Next(4) == 0) Enqueue([0x12, 0xFD, 0xFE]);                                                 // spazzatura
            if (Noise && rng.Next(5) == 0) Enqueue([0xFE, 0xFE, address, 0xE0, 0x03, 0xFC]);                           // collisione
            if (data.Length < 6 || data[0] != 0xFE || data[1] != 0xFE || data[^1] != 0xFD) return;
            byte to = data[2], from = data[3];
            var body = data[4..^1].ToArray();
            if (to != address && to != 0x00) return;
            if (DropNext > 0) { DropNext--; return; }
            byte[]? reply = Handle(body);
            if (reply == null) return;
            if (Noise && rng.Next(4) == 0) Enqueue([0xFE, 0xFE, 0xE0, address, 0xFB, 0xFD]);   // risposta a un altro controller
            var f = new byte[reply.Length + 5];
            f[0] = 0xFE; f[1] = 0xFE; f[2] = from; f[3] = address; reply.CopyTo(f, 4); f[^1] = 0xFD;
            Enqueue(f);
        }

        private byte[]? Handle(byte[] b)
        {
            byte[] ok = [0xFB], ng = [0xFA];
            if (RejectAll) return ng;
            switch (b)
            {
                case [0x19, 0x00]: return [0x19, 0x00, address];
                case [0x03]:
                    {
                        var r = new byte[6]; r[0] = 0x03;
                        long v = Freq;
                        for (int i = 1; i <= 5; i++) { r[i] = (byte)((v / 10 % 10) << 4 | v % 10); v /= 100; }
                        return r;
                    }
                case [0x05, _, _, _, _, _]:
                    {
                        long v = 0;
                        for (int i = 5; i >= 1; i--) v = v * 100 + (b[i] >> 4) * 10 + (b[i] & 15);
                        Freq = v; return ok;
                    }
                case [0x04]: return [0x04, Mode, Filter];
                case [0x06, var m, var fl]: Mode = m; Filter = fl; return ok;
                case [0x1A, 0x06]: return [0x1A, 0x06, Data, Data != 0 ? Filter : (byte)0];
                case [0x1A, 0x06, var d, _]: Data = d; return ok;
                case [0x1A, 0x05, 0x00, 0x85]: return [0x1A, 0x05, 0x00, 0x85, DataMod];
                case [0x1A, 0x05, 0x00, 0x85, var dm]:
                    if (Ptt || dm > 5) return ng;
                    DataMod = dm; return ok;
                case [0x1C, 0x00]: return [0x1C, 0x00, (byte)(Ptt ? 1 : 0)];
                case [0x1C, 0x00, var p]:
                    Ptt = p != 0; if (Ptt) PttOn++; else PttOff++;
                    return ok;
                default: return ng;
            }
        }

        private void Enqueue(ReadOnlySpan<byte> d) { lock (_out) foreach (var x in d) _out.Enqueue(x); }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            lock (_out)
            {
                if (_out.Count == 0) { Thread.Sleep(Math.Min(timeoutMs, 2)); return 0; }
                int n = Math.Min(buffer.Length, 1 + rng.Next(Math.Min(_out.Count, 7)));   // risposte spezzate
                for (int i = 0; i < n; i++) buffer[i] = _out.Dequeue();
                return n;
            }
        }

        public void DiscardInput() { lock (_out) _out.Clear(); }
        public void Dispose() => Disposed = true;
    }

    public static int Run(Random rng)
    {
        int fails = 0;
        void Check(bool ok, string what) { if (!ok) { fails++; Console.WriteLine($"  CAT DIFF: {what}"); } }

        // BCD
        Span<byte> bcd = stackalloc byte[5];
        foreach (long hz in (long[])[0, 1, 9, 10, 7_074_000, 14_074_000, 50_313_000, 144_174_000, 1_296_174_000, 9_999_999_999])
        {
            IcomCiv.ToBcd(hz, bcd);
            Check(IcomCiv.FromBcd(bcd) == hz, $"BCD {hz}");
        }
        IcomCiv.ToBcd(14_074_000, bcd);
        Check(bcd.SequenceEqual((byte[])[0x00, 0x40, 0x07, 0x14, 0x00]), "BCD 14.074 = 00 40 07 14 00");

        // indirizzo automatico: MK2 (B6h), IC-7300 (94h), indirizzo non standard (via broadcast)
        foreach (byte addr in (byte[])[0xB6, 0x94, 0x5A])
        {
            var fake = new FakeIcom(new Random(rng.Next()), addr);
            using var civ = new IcomCiv(fake, null) { TimeoutMilliseconds = 300 };
            Check(civ.Address == addr, $"indirizzo {addr:X2}h rilevato come {civ.Address:X2}h");
        }

        // dialogo con rumore, eco e risposte spezzate
        {
            var fake = new FakeIcom(new Random(rng.Next()), 0xB6);
            var civ = new IcomCiv(fake, null) { TimeoutMilliseconds = 300 };
            Check(civ.ModelName == "IC-7300MK2", "nome modello");
            for (int i = 0; i < 300; i++)
            {
                long f = 1_800_000 + rng.NextInt64(52_000_000);
                civ.SetFrequencyHz(f);
                Check(fake.Freq == f, $"set {f}");
                Check(civ.ReadFrequencyHz() == f, $"read {f}");
                var mode = rng.Next(2) == 0 ? IcomMode.Usb : IcomMode.Lsb;
                bool data = rng.Next(2) == 0;
                int fil = 1 + rng.Next(3);
                civ.SetMode(mode, data, fil);
                Check(civ.ReadMode() == new IcomModeInfo(mode, fil, data), $"modo {mode} {data} {fil}");
            }
            fake.Echo = false;      // CI-V Echo Back OFF
            civ.SetPtt(true);
            Check(fake.Ptt && civ.ReadPtt(), "PTT on");
            civ.SetPtt(false);
            Check(!fake.Ptt && !civ.ReadPtt(), "PTT off");

            // trama persa: si ritenta
            fake.DropNext = 1;
            Check(civ.ReadFrequencyHz() == fake.Freq, "ritentativo dopo trama persa");

            // NG
            fake.RejectAll = true;
            bool rejected = false;
            try { civ.SetFrequencyHz(7_074_000); } catch (IcomCommandRejectedException) { rejected = true; }
            Check(rejected, "NG -> IcomCommandRejectedException");
            fake.RejectAll = false;

            // radio muta: timeout
            fake.DropNext = 10;
            civ.TimeoutMilliseconds = 100;
            bool timeout = false;
            try { civ.ReadFrequencyHz(); } catch (TimeoutException) { timeout = true; }
            Check(timeout, "radio muta -> TimeoutException");
            fake.DropNext = 0;
            civ.TimeoutMilliseconds = 300;

            // DATA MOD: LAN -> USB e ritorno
            Check(civ.ReadDataModulation() == "LAN", "DATA MOD letto LAN");
            Check(civ.SelectUsbDataModulation() == "DATA MOD LAN -> USB" && fake.DataMod == 1, "DATA MOD impostato a USB");
            Check(civ.SelectUsbDataModulation() == null, "DATA MOD gia' USB: nessun cambio");
            Check(civ.RestoreDataModulation() == "DATA MOD -> LAN" && fake.DataMod == 5, "DATA MOD rimesso a LAN");
            Check(civ.RestoreDataModulation() == null, "niente da rimettere");
            fake.DataMod = 3;
            Check(civ.SelectUsbDataModulation() == null && fake.DataMod == 3, "MIC,USB accettato senza cambi");
            fake.DataMod = 5;
            civ.SetPtt(true);
            bool refused = false;
            try { civ.SelectUsbDataModulation(); } catch (InvalidOperationException) { refused = true; }
            Check(refused && fake.DataMod == 5, "DATA MOD non si cambia in trasmissione");
            civ.SetPtt(false);
            civ.SelectUsbDataModulation();

            // chiusura in trasmissione: il PTT si rilascia e DATA MOD torna com'era
            civ.SetPtt(true);
            civ.Dispose();
            Check(!fake.Ptt && fake.Disposed, "Dispose rilascia il PTT e chiude la porta");
            Check(fake.DataMod == 5, "Dispose rimette DATA MOD a LAN");
            Console.WriteLine($"  cat: {fake.Writes} trame scambiate, PTT on/off {fake.PttOn}/{fake.PttOff}");
        }

        // radio spenta (standby, USB collegato): NG a tutto, anche a 19 00
        {
            var fake = new FakeIcom(new Random(2), 0xB6) { RejectAll = true };
            string? msg = null;
            try { using var civ = new IcomCiv(fake, null) { TimeoutMilliseconds = 100 }; } catch (IcomCommandRejectedException ex) { msg = ex.Message; }
            Check(msg != null && msg.Contains("B6h") && msg.Contains("spenta") && fake.Disposed, $"radio spenta -> messaggio chiaro ({msg})");
        }

        // nessuna radio: errore chiaro, porta chiusa
        {
            var fake = new FakeIcom(new Random(1), 0xB6) { DropNext = 1000 };
            bool timeout = false;
            try { using var civ = new IcomCiv(fake, null) { TimeoutMilliseconds = 50 }; } catch (TimeoutException) { timeout = true; }
            Check(timeout && fake.Disposed, "nessuna radio -> TimeoutException e porta chiusa");
        }

        Console.WriteLine($"cat (CI-V simulato): {(fails == 0 ? "OK" : $"{fails} errori")}");
        return fails;
    }
}
