namespace Pulse;

// Frozen equivalent of the 4.2 projection path, for offline comparison only.
// The old warning monitor estimated a physical GiB/s slope in two windows.
// If it returned no estimate, the scheduler sometimes used a second forecast.
internal sealed class LegacyProjection
{
    private readonly Queue<(double Time, double Used, double Limit)> samples = new();
    private readonly LegacyKalman fallback = new();
    private double last = -1;

    public double Update(in Tick tick)
    {
        double t = tick.At / 1000d;
        double used = tick.Used * tick.Limit / 100;
        if (last >= 0 && (t - last > 10 || t < last)) samples.Clear();
        last = t;
        while (samples.Count > 0 && t - samples.Peek().Time > 310) samples.Dequeue();
        (double Time, double Used, double Limit)? prev = null, mid = null;
        foreach (var point in samples)
        {
            if (t - point.Time >= 45) prev = point;
            if (t - point.Time >= 20) mid = point;
        }
        samples.Enqueue((t, used, tick.Limit));
        fallback.Update(tick.Used, tick.Limit, tick.At);

        if (prev is { } a && mid is { } b && Math.Abs(tick.Limit - a.Limit) < .2 &&
            tick.Limit > 0 && used > b.Used && b.Used > a.Used)
        {
            double speed = Math.Min((used - b.Used) / (t - b.Time), (b.Used - a.Used) / (b.Time - a.Time));
            if (speed > .008 && tick.Used >= 65)
            {
                double seconds = (tick.Limit * .95 - used) / speed;
                if (seconds is > 0 and < 600) return Math.Ceiling(seconds);
            }
        }
        return tick.Used >= 80 ? fallback.ForecastTo95Sec : double.NaN;
    }
}

internal sealed class LegacyKalman
{
    private double commit, velocity;
    private double p00 = 1.0, p01 = 0.0, p11 = 0.5;
    private double lastLimit = double.NaN;
    private long lastMs = -1;
    private bool initialized;
    private int rising;
    private double previous;

    internal double ForecastTo95Sec
    {
        get
        {
            if (!initialized) return double.NaN;
            if (commit >= 95.0) return 0.0;
            if (rising < 4 || velocity <= 0.001) return double.NaN;
            return Math.Min(86400.0, (95.0 - commit) / velocity);
        }
    }

    internal void Reset(double commitPct, double limitGiB, long nowMs)
    {
        previous = commit = commitPct;
        rising = 0;
        velocity = 0.0;
        p00 = 1.0;
        p01 = 0.0;
        p11 = 0.5;
        lastLimit = limitGiB;
        lastMs = nowMs;
        initialized = double.IsFinite(commitPct);
    }

    internal void Update(double commitPct, double limitGiB, long nowMs)
    {
        if (!double.IsFinite(commitPct)) { Reset(double.NaN, limitGiB, nowMs); return; }
        rising = commitPct > previous + 0.005 ? Math.Min(1000, rising + 1) : 0;
        previous = commitPct;

        // Reset velocity covariance on CommitLimit jumps (pagefile growth) or suspend gaps.
        bool limitJumped = double.IsFinite(lastLimit) && double.IsFinite(limitGiB)
            && Math.Abs(limitGiB - lastLimit) / Math.Max(1.0, lastLimit) > 0.02;
        if (!initialized || limitJumped || nowMs <= lastMs || nowMs - lastMs > 10000)
        {
            Reset(commitPct, limitGiB, nowMs);
            return;
        }

        double dt = Math.Clamp((nowMs - lastMs) / 1000.0, 0.05, 10.0);
        lastMs = nowMs;
        if (double.IsFinite(limitGiB)) lastLimit = limitGiB;

        const double q = 0.02; // process acceleration spectral density
        const double r = 0.25; // measurement variance (%^2)

        // Predict: x^- = F x, P^- = F P F^T + Q
        double cPred = commit + dt * velocity;
        double vPred = velocity;
        double fp00 = p00 + dt * p01;
        double fp01 = p01 + dt * p11;
        double fp10 = p01;
        double fp11 = p11;
        double p00m = fp00 + dt * fp01 + q * (dt * dt * dt / 3.0);
        double p01m = fp01 + q * (dt * dt / 2.0);
        double p11m = fp11 + q * dt;
        double p10m = p01m;

        // Innovation
        double nu = commitPct - cPred;
        double s = Math.Max(1e-6, p00m + r);
        double k0 = p00m / s;
        double k1 = p10m / s;

        commit = Math.Clamp(cPred + k0 * nu, 0.0, 100.0);
        velocity = vPred + k1 * nu;

        // Joseph-form covariance update: P = (I - K H) P^- (I - K H)^T + K R K^T
        double a00 = 1.0 - k0;
        double a10 = -k1;
        // M = (I - K H) * P^-
        double m00 = a00 * p00m;
        double m01 = a00 * p01m;
        double m10 = a10 * p00m + p10m;
        double m11 = a10 * p01m + p11m;
        // P = M * (I - K H)^T + K * R * K^T
        p00 = Math.Max(1e-6, m00 * a00 + k0 * r * k0);
        double newP01 = m00 * a10 + m01 + k0 * r * k1;
        p11 = Math.Max(1e-6, m10 * a10 + m11 + k1 * r * k1);
        p01 = newP01;
    }
}
