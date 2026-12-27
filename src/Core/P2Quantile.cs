#nullable enable
using System;

namespace Pulse;

/// <summary>
/// Zero-allocation Jain-Chlamtac 5-marker P² streaming quantile estimator.
/// Intended for long-horizon (60s / episode) summaries; use exact 3s window for live frame pacing.
/// </summary>
internal sealed class P2Quantile
{
    readonly double p;
    readonly double[] q = new double[5];
    readonly double[] n = new double[5];
    readonly double[] np = new double[5];
    readonly double[] dn = new double[5];
    int count;

    public P2Quantile(double quantile)
    {
        if (!double.IsFinite(quantile) || quantile is <= 0 or >= 1)
            throw new ArgumentOutOfRangeException(nameof(quantile));
        p = quantile;
        Reset();
    }

    public int Count => count;

    public void Reset()
    {
        count = 0;
        Array.Clear(q);
        Array.Clear(n);
        np[0] = 1;
        np[1] = 1 + 2 * p;
        np[2] = 1 + 4 * p;
        np[3] = 3 + 2 * p;
        np[4] = 5;
        dn[0] = 0;
        dn[1] = p / 2;
        dn[2] = p;
        dn[3] = (1 + p) / 2;
        dn[4] = 1;
    }

    public void Observe(double x)
    {
        if (!double.IsFinite(x)) return;

        if (count < 5)
        {
            q[count++] = x;
            if (count == 5)
            {
                Array.Sort(q);
                for (int i = 0; i < 5; i++) n[i] = i + 1;
            }
            return;
        }

        count++;
        int k;
        if (x < q[0]) { q[0] = x; k = 0; }
        else if (x < q[1]) k = 0;
        else if (x < q[2]) k = 1;
        else if (x < q[3]) k = 2;
        else if (x <= q[4]) k = 3;
        else { q[4] = x; k = 3; }

        for (int i = k + 1; i < 5; i++) n[i] += 1;
        for (int i = 0; i < 5; i++) np[i] += dn[i];

        for (int i = 1; i <= 3; i++)
        {
            double d = np[i] - n[i];
            if ((d >= 1 && n[i + 1] - n[i] > 1) || (d <= -1 && n[i - 1] - n[i] < -1))
            {
                int sign = d >= 0 ? 1 : -1;
                double qp = Parabolic(i, sign);
                if (qp > q[i - 1] && qp < q[i + 1]) q[i] = qp;
                else q[i] = Linear(i, sign);
                n[i] += sign;
            }
        }
    }

    double Parabolic(int i, int d)
    {
        double den = n[i + 1] - n[i - 1];
        double denR = n[i + 1] - n[i];
        double denL = n[i] - n[i - 1];
        if (den == 0 || denR == 0 || denL == 0) return q[i];
        double term1 = (n[i] - n[i - 1] + d) * (q[i + 1] - q[i]) / denR;
        double term2 = (n[i + 1] - n[i] - d) * (q[i] - q[i - 1]) / denL;
        return q[i] + d / den * (term1 + term2);
    }

    double Linear(int i, int d)
    {
        double den = n[i + d] - n[i];
        return den == 0 ? q[i] : q[i] + d * (q[i + d] - q[i]) / den;
    }

    public double Value
    {
        get
        {
            if (count == 0) return double.NaN;
            if (count >= 5) return q[2];
            Span<double> tmp = stackalloc double[4];
            for (int i = 0; i < count; i++) tmp[i] = q[i];
            for (int i = 1; i < count; i++)
            {
                double key = tmp[i];
                int j = i - 1;
                while (j >= 0 && tmp[j] > key) { tmp[j + 1] = tmp[j]; j--; }
                tmp[j + 1] = key;
            }
            int idx = Math.Clamp((int)Math.Ceiling(p * count) - 1, 0, count - 1);
            return tmp[idx];
        }
    }
}
