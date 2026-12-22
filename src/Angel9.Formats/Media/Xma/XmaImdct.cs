namespace Angel9.Formats.Media.Xma;

/// <summary>
/// The inverse MDCT of one block size: <c>n</c> coefficients become <c>2n</c> samples,
/// <c>y[t] = scale · Σ X[k] cos(π/n · (t + ½ + n/2) · (k + ½))</c>. It runs as a DCT-IV
/// through a complex FFT of <c>n/2</c> points, then unfolds the DCT-IV's output by the
/// transform's symmetries. Not thread-safe: it works in its own buffers.
/// </summary>
internal sealed class XmaImdct
{
    private readonly int _n;
    private readonly float[] _preCos, _preSin;    // e^(-iπj/n), j < n/2
    private readonly float[] _postCos, _postSin;  // e^(-iπ(p + ¼)/n), p < n/2
    private readonly float[] _fftCos, _fftSin;    // e^(-2πik/(n/2)), k < n/4
    private readonly int[] _reverse;              // bit-reversed order of n/2 points
    private readonly float[] _re, _im, _dct;

    /// <param name="n">Coefficients per block: a power of two, at least 4.</param>
    public XmaImdct(int n)
    {
        if (n < 4 || (n & (n - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(n), n, "The block size must be a power of two of at least 4.");
        }

        _n = n;
        int half = n / 2;
        _preCos = new float[half];
        _preSin = new float[half];
        _postCos = new float[half];
        _postSin = new float[half];
        for (int j = 0; j < half; j++)
        {
            double a = Math.PI * j / n;
            _preCos[j] = (float)Math.Cos(a);
            _preSin[j] = (float)-Math.Sin(a);
            double b = Math.PI * (j + 0.25) / n;
            _postCos[j] = (float)Math.Cos(b);
            _postSin[j] = (float)-Math.Sin(b);
        }

        _fftCos = new float[Math.Max(1, half / 2)];
        _fftSin = new float[_fftCos.Length];
        for (int k = 0; k < half / 2; k++)
        {
            double a = 2 * Math.PI * k / half;
            _fftCos[k] = (float)Math.Cos(a);
            _fftSin[k] = (float)-Math.Sin(a);
        }

        int bits = int.Log2(half);
        _reverse = new int[half];
        for (int i = 0; i < half; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
            {
                r |= ((i >> b) & 1) << (bits - 1 - b);
            }

            _reverse[i] = r;
        }

        _re = new float[half];
        _im = new float[half];
        _dct = new float[n];
    }

    public int Size => _n;

    /// <summary>
    /// The DCT-IV: <c>output[m] = Σ input[k] cos(π/n · (m + ½) · (k + ½))</c>.
    /// Even inputs and reversed odd inputs pair into complex points; after the FFT each point
    /// gives one even output (its real part) and one odd output from the end (minus its imaginary part).
    /// </summary>
    public void DctIV(ReadOnlySpan<float> input, Span<float> output)
    {
        int n = _n, half = n / 2;
        for (int j = 0; j < half; j++)
        {
            float a = input[2 * j], b = input[n - 1 - (2 * j)];
            int at = _reverse[j];
            _re[at] = (a * _preCos[j]) - (b * _preSin[j]);
            _im[at] = (a * _preSin[j]) + (b * _preCos[j]);
        }

        Fft();
        for (int p = 0; p < half; p++)
        {
            float re = (_re[p] * _postCos[p]) - (_im[p] * _postSin[p]);
            float im = (_re[p] * _postSin[p]) + (_im[p] * _postCos[p]);
            output[2 * p] = re;
            output[n - 1 - (2 * p)] = -im;
        }
    }

    /// <summary>
    /// The full inverse MDCT into <paramref name="output"/> (2n samples). The middle half is the
    /// DCT-IV of the reversed coefficients with alternate signs flipped; the first quarter mirrors
    /// the second with its sign flipped, and the last quarter mirrors the third.
    /// </summary>
    public void Inverse(ReadOnlySpan<float> coefficients, Span<float> output, float scale)
    {
        int n = _n, half = n / 2;
        Span<float> mid = output.Slice(half, n);
        for (int k = 0; k < n; k++)
        {
            float x = coefficients[n - 1 - k];
            mid[k] = (k & 1) == 0 ? x : -x;
        }

        DctIV(mid, _dct);
        for (int m = 0; m < n; m++)
        {
            mid[m] = ((m & 1) == 0 ? _dct[m] : -_dct[m]) * scale;
        }

        for (int t = 0; t < half; t++)
        {
            output[half - 1 - t] = -mid[t];
            output[n + half + t] = mid[n - 1 - t];
        }
    }

    /// <summary>In-place radix-2 FFT (forward, e^(-2πi·jk/N)) of the points in <c>_re</c>/<c>_im</c>, already in bit-reversed order.</summary>
    private void Fft()
    {
        int points = _n / 2;
        for (int size = 2; size <= points; size <<= 1)
        {
            int span = size >> 1;
            int step = points / size;
            for (int start = 0; start < points; start += size)
            {
                for (int k = 0; k < span; k++)
                {
                    float wr = _fftCos[k * step], wi = _fftSin[k * step];
                    int a = start + k, b = a + span;
                    float tr = (_re[b] * wr) - (_im[b] * wi);
                    float ti = (_re[b] * wi) + (_im[b] * wr);
                    _re[b] = _re[a] - tr;
                    _im[b] = _im[a] - ti;
                    _re[a] += tr;
                    _im[a] += ti;
                }
            }
        }
    }
}

/// <summary>Sine windows for the overlap between blocks.</summary>
internal static class XmaWindows
{
    private static readonly float[][] Rising = [Make(128), Make(256), Make(512)];

    /// <summary>The rising half of a sine window over <paramref name="length"/> samples (128, 256 or 512): <c>sin((i + ½)·π / (2·length))</c>.</summary>
    public static ReadOnlySpan<float> Rise(int length) => Rising[int.Log2(length) - 7];

    public static float[] Make(int length)
    {
        float[] w = new float[length];
        for (int i = 0; i < length; i++)
        {
            w[i] = (float)Math.Sin((i + 0.5) * Math.PI / (2.0 * length));
        }

        return w;
    }
}
