namespace PipelineWatch;

/// <summary>The built-in siren, generated in memory as a WAV (shared by Windows and Linux).</summary>
static class SirenWav
{
    // ~1.6 s cycle: two rising/falling sweeps (700–1500 Hz) followed by a short gap.
    public static MemoryStream Build()
    {
        const int rate = 22050;
        const double sweep = 0.6, gap = 0.4;
        int sweepSamples = (int)(rate * sweep), gapSamples = (int)(rate * gap);
        int total = sweepSamples * 2 + gapSamples;
        var samples = new short[total];
        double phase = 0;
        for (int i = 0; i < sweepSamples * 2; i++)
        {
            double t = (i % sweepSamples) / (double)sweepSamples;           // 0..1 within a sweep
            double tri = t < 0.5 ? t * 2 : (1 - t) * 2;                      // up then down
            double freq = 700 + 800 * tri;
            phase += 2 * Math.PI * freq / rate;
            double env = Math.Min(1, Math.Min(i, sweepSamples * 2 - i) / (rate * 0.01)); // avoid clicks
            // square-ish wave cuts through better than a pure sine
            double v = Math.Tanh(3 * Math.Sin(phase)) * 0.85 * env;
            samples[i] = (short)(v * short.MaxValue);
        }

        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        int dataBytes = total * 2;
        w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(dataBytes);
        foreach (var s in samples) w.Write(s);
        w.Flush();
        ms.Position = 0;
        return ms;
    }
}
