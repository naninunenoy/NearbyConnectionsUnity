#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NearbyConnections;
using UnityEngine;

// In the Editor the demo runs on an in-memory network. A bot takes the other role, approves every request,
// answers echoes and joins the lobby, so each tab works in play mode without a second device.
internal sealed class DemoEditorPeer
{
    public const string BotName = "Editor bot";
    // A small one-way delay so measured round trips are not zero.
    private readonly NearbyInMemoryNetwork network = new() { Latency = 0.01 };
    private DemoConnection bot;

    public NearbyClient Create(NearbyOptions options, bool host)
    {
        var client = NearbyClient.Create(options, network);
        StartBot(options, !host);
        return client;
    }

    private void StartBot(NearbyOptions options, bool host)
    {
        bot?.End("Replaced.");
        var connection = new DemoConnection((botOptions, _) => NearbyClient.Create(botOptions, network));
        bot = connection;
        var echo = new DemoEcho(connection);
        var group = new DemoGroup(connection);
        bool isEcho = options.ServiceId == DemoEcho.ServiceId;
        var requested = new HashSet<string>();
        var answered = new HashSet<long>();
        bool readySent = false;

        connection.StatusChanged += message => Debug.Log($"[{BotName}] {message}");
        connection.Opened += () =>
        {
            if (!isEcho && host) group.Host(BotName);
        };
        connection.Connected += (id, name) =>
        {
            if (!isEcho) Run(() => group.Connect(id, name));
        };
        connection.Disconnected += id =>
        {
            if (!isEcho) Run(() => group.Disconnect(id));
        };
        connection.Received += (id, bytes) => Run(() => isEcho ? echo.Receive(id, bytes) : group.Receive(id, bytes));
        connection.Changed += () =>
        {
            if (bot != connection || !connection.Active) return;
            foreach (var request in connection.Requests.Where(request => answered.Add(request.Id)).ToArray())
                Run(() => connection.Respond(request.Id, true));
            if (!host && connection.Peers.Count == 0)
                foreach (var endpoint in connection.Discovered.Where(endpoint => requested.Add(endpoint.Id)).ToArray())
                    Run(() => connection.Connect(endpoint.Id));
        };
        group.Changed += () =>
        {
            if (bot != connection || !group.Joined)
            {
                readySent = false;
                return;
            }
            if (!readySent)
            {
                readySent = true;
                Run(() => group.SetReady(true));
            }
            else if (group.CanStart) Run(group.StartScene);
        };
        Run(() => connection.Start(host, BotName, options.ServiceId, options.Strategy));
    }

    private static async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Debug.Log($"[{BotName}] {exception.Message}"); }
    }
}
#endif
