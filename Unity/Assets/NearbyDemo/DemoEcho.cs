using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MessagePack;
using UnityEngine;

internal sealed class DemoEcho
{
    public const string ServiceId = "com.example.nearbyconnections.demo";
    public static readonly int[] MeasureRates = { 10, 20, 30 };
    private const double MeasureSeconds = 10;
    private const double MeasureGraceSeconds = 2;
    private readonly DemoConnection connection;
    private readonly Dictionary<string, (Guid token, double time)> pings = new();
    private Measurement measurement;

    public DemoEcho(DemoConnection connection)
    {
        this.connection = connection;
        connection.Disconnected += id => pings.Remove(id);
        connection.Ended += pings.Clear;
    }

    public bool Measuring => measurement != null;

    public async Task Send(string endpoint)
    {
        var message = new EchoMessage { Token = Guid.NewGuid() };
        pings[endpoint] = (message.Token, Time.realtimeSinceStartupAsDouble);
        connection.Report($"Waiting for echo from {endpoint}…");
        await connection.Send(endpoint, Pack(message));
    }

    /// <summary>Sends numbered echoes at <paramref name="rate"/> per second and reports RTT, loss and queue depth.</summary>
    public void Measure(string endpoint, int rate)
    {
        if (measurement != null)
        {
            connection.Report("A measurement is already running.");
            return;
        }
        double now = Time.realtimeSinceStartupAsDouble;
        measurement = new Measurement(endpoint, rate, now, connection.SessionVersion);
        connection.ResetReceiveQueuePeak();
        connection.Report($"Measuring RTT at {rate}/s for {MeasureSeconds:F0} s…");
    }

    public void Update()
    {
        var current = measurement;
        if (current == null) return;
        if (current.Session != connection.SessionVersion || !connection.Peers.ContainsKey(current.Endpoint))
        {
            measurement = null;
            if (current.Session == connection.SessionVersion) connection.Report("Measurement stopped: the device disconnected.");
            return;
        }

        double now = Time.realtimeSinceStartupAsDouble;
        int total = (int)(current.Rate * MeasureSeconds);
        // Catch up after a slow frame so the average rate stays as requested.
        while (current.Sent < total && now >= current.Start + (double)current.Sent / current.Rate)
            _ = SendNumbered(current, ++current.Sent);
        if (now >= current.Start + MeasureSeconds + MeasureGraceSeconds) Finish(current);
    }

    public async Task Receive(string endpoint, byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > 64) return;
        EchoMessage message;
        try
        {
            message = MessagePackSerializer.Deserialize<EchoMessage>(bytes, MessagePackSerializerOptions.DefaultAot);
        }
        catch (MessagePackSerializationException)
        {
            return;
        }

        if (message == null || message.Token == Guid.Empty) return;
        if (!message.IsReply)
        {
            message.IsReply = true;
            int session = connection.SessionVersion;
            byte[] reply = Pack(message);
            await connection.Send(endpoint, reply);
            if (connection.SessionVersion == session && message.Sequence == 0)
                connection.Report($"Echoed {reply.Length} bytes to {endpoint}.");
        }
        else if (message.Sequence != 0)
        {
            var current = measurement;
            if (current != null && current.Endpoint == endpoint && current.Token == message.Token &&
                current.Outstanding.Remove(message.Sequence, out double sent))
                current.Rtts.Add((Time.realtimeSinceStartupAsDouble - sent) * 1000);
        }
        else if (pings.TryGetValue(endpoint, out var ping) && message.Token == ping.token)
        {
            pings.Remove(endpoint);
            double ms = (Time.realtimeSinceStartupAsDouble - ping.time) * 1000;
            connection.Report($"Verified {bytes.Length} bytes from {endpoint}. RTT {ms:F1} ms.");
        }
    }

    private async Task SendNumbered(Measurement current, int sequence)
    {
        var message = new EchoMessage { Token = current.Token, Sequence = sequence };
        current.Outstanding[sequence] = Time.realtimeSinceStartupAsDouble;
        try
        {
            await connection.Send(current.Endpoint, Pack(message));
        }
        catch (Exception)
        {
            current.SendErrors++;
        }
    }

    private void Finish(Measurement current)
    {
        measurement = null;
        var rtts = current.Rtts.OrderBy(value => value).ToArray();
        int lost = current.Sent - rtts.Length;
        string summary = rtts.Length == 0
            ? $"{current.Rate}/s: sent {current.Sent}, no replies."
            : $"{current.Rate}/s: sent {current.Sent}, lost {lost}, RTT median {Percentile(rtts, 0.5):F1} ms, " +
              $"p95 {Percentile(rtts, 0.95):F1} ms, max {rtts[^1]:F1} ms, peak queue {connection.ReceiveQueuePeak}.";
        if (current.SendErrors != 0) summary += $" Send errors {current.SendErrors}.";
        connection.Report(summary);
        Debug.Log($"[Nearby RTT] {SystemInfo.deviceModel} ({SystemInfo.operatingSystem}) to {current.Endpoint}, " +
                  $"{MeasureSeconds:F0} s: {summary}");
    }

    // Nearest-rank percentile of sorted values.
    private static double Percentile(double[] sorted, double fraction) =>
        sorted[Math.Clamp((int)Math.Ceiling(fraction * sorted.Length) - 1, 0, sorted.Length - 1)];

    private static byte[] Pack(EchoMessage message) =>
        MessagePackSerializer.Serialize(message, MessagePackSerializerOptions.DefaultAot);

    private sealed class Measurement
    {
        public readonly string Endpoint;
        public readonly int Rate;
        public readonly double Start;
        public readonly int Session;
        public readonly Guid Token = Guid.NewGuid();
        public readonly Dictionary<int, double> Outstanding = new();
        public readonly List<double> Rtts = new();
        public int Sent;
        public int SendErrors;

        public Measurement(string endpoint, int rate, double start, int session)
        {
            Endpoint = endpoint;
            Rate = rate;
            Start = start;
            Session = session;
        }
    }
}

[MessagePackObject]
internal sealed partial class EchoMessage
{
    [Key(0)] public bool IsReply { get; set; }
    [Key(1)] public Guid Token { get; set; }
    // Non-zero for numbered RTT measurements.
    [Key(2)] public int Sequence { get; set; }
}
