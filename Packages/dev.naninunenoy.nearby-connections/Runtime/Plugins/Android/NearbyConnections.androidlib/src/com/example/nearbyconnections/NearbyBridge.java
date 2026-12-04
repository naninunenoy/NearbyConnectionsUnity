package com.example.nearbyconnections;

import android.content.Context;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;

import com.google.android.gms.common.ConnectionResult;
import com.google.android.gms.common.GoogleApiAvailability;
import com.google.android.gms.common.api.ApiException;
import com.google.android.gms.nearby.Nearby;
import com.google.android.gms.nearby.connection.AdvertisingOptions;
import com.google.android.gms.nearby.connection.ConnectionInfo;
import com.google.android.gms.nearby.connection.ConnectionLifecycleCallback;
import com.google.android.gms.nearby.connection.ConnectionResolution;
import com.google.android.gms.nearby.connection.ConnectionsClient;
import com.google.android.gms.nearby.connection.ConnectionsStatusCodes;
import com.google.android.gms.nearby.connection.DiscoveredEndpointInfo;
import com.google.android.gms.nearby.connection.DiscoveryOptions;
import com.google.android.gms.nearby.connection.EndpointDiscoveryCallback;
import com.google.android.gms.nearby.connection.Payload;
import com.google.android.gms.nearby.connection.PayloadCallback;
import com.google.android.gms.nearby.connection.PayloadTransferUpdate;
import com.google.android.gms.nearby.connection.Strategy;
import com.google.android.gms.tasks.Task;
import com.example.nearbyconnections.NearbyProtocol.NearbyCommand;
import com.example.nearbyconnections.NearbyProtocol.NearbyConnectionStatus;
import com.example.nearbyconnections.NearbyProtocol.NearbyError;
import com.example.nearbyconnections.NearbyProtocol.NearbyMessage;
import com.example.nearbyconnections.NearbyProtocol.NearbyStrategy;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.Executor;
import java.util.function.Supplier;

// Codes and messages come from NearbyProtocol.java, generated from the C# definitions.
public final class NearbyBridge {
    private static final int MAX_EVENTS = 256, MAX_PAYLOAD_EVENTS = 128;
    private static final int MAX_RECEIVE_BYTES = 4 * 1024 * 1024;
    // Every bridge runs on the same Android looper. Keep request IDs distinct across sessions.
    private static long nextRequest;

    private static final class Peer {
        final ConnectionLifecycleCallback lifecycle;
        final long request;
        boolean approved;
        boolean connected;

        Peer(ConnectionLifecycleCallback lifecycle, long request) {
            this.lifecycle = lifecycle;
            this.request = request;
        }
    }

    private final Handler main = new Handler(Looper.getMainLooper());
    private final Executor callbacks = command -> main.post(command);
    private final Context context;
    private final String service;
    private final Strategy strategy;
    private final ArrayDeque<NearbyMessage> events = new ArrayDeque<>();
    private final Map<String, Peer> peers = new HashMap<>();
    private final Map<Long, String> requests = new HashMap<>();
    private final Map<String, ConnectionLifecycleCallback> outgoing = new HashMap<>();
    private final Set<String> discovered = new HashSet<>();
    private ConnectionsClient client;
    private ConnectionLifecycleCallback advertising;
    private EndpointDiscoveryCallback discovery;
    private int queuedBytes;
    private int queuedPayloads;
    private boolean closed;

    public NearbyBridge(Context context, String service, int strategy) {
        this.context = context.getApplicationContext();
        this.service = service;
        this.strategy = strategy == NearbyStrategy.POINT_TO_POINT ? Strategy.P2P_POINT_TO_POINT : Strategy.P2P_STAR;
    }

    public static String[] missingPermissions(Context context) {
        int api = Build.VERSION.SDK_INT;
        ArrayList<String> permissions = new ArrayList<>();
        if (api <= 32) permissions.add("android.permission.ACCESS_COARSE_LOCATION");
        if (api >= 29 && api <= 32) permissions.add("android.permission.ACCESS_FINE_LOCATION");
        if (api >= 31) {
            permissions.add("android.permission.BLUETOOTH_ADVERTISE");
            permissions.add("android.permission.BLUETOOTH_CONNECT");
            permissions.add("android.permission.BLUETOOTH_SCAN");
        }
        if (api >= 33) permissions.add("android.permission.NEARBY_WIFI_DEVICES");
        if (api >= 37 && context.getApplicationInfo().targetSdkVersion >= 37) {
            permissions.add("android.permission.ACCESS_LOCAL_NETWORK");
        }
        permissions.removeIf(permission -> context.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED);
        return permissions.toArray(new String[0]);
    }

    public synchronized NearbyMessage poll() {
        NearbyMessage event = events.poll();
        if (event != null && event.bytes != null) {
            queuedBytes -= event.bytes.length;
            queuedPayloads--;
        }
        return event;
    }

    public synchronized int queued() {
        return events.size();
    }

    private boolean enqueue(NearbyMessage event) {
        synchronized (this) {
            if (closed) return false;
            if (event.bytes != null) {
                if (queuedPayloads >= MAX_PAYLOAD_EVENTS ||
                        event.bytes.length > MAX_RECEIVE_BYTES - queuedBytes) return false;
                queuedBytes += event.bytes.length;
                queuedPayloads++;
            }
            if (events.size() < MAX_EVENTS) {
                events.add(event);
                return true;
            }
            clearQueue();
            events.add(NearbyMessage.makeOverflow(null));
        }
        stop();
        return false;
    }

    private void clearQueue() {
        events.clear();
        queuedBytes = 0;
        queuedPayloads = 0;
    }

    public void close() {
        main.post(() -> {
            synchronized (this) {
                clearQueue();
            }
            stop();
        });
    }

    private void stop() {
        if (closed) return;
        closed = true;
        if (client != null) {
            cleanup(client::stopAdvertising);
            cleanup(client::stopDiscovery);
            cleanup(client::stopAllEndpoints);
        }
        peers.clear();
        requests.clear();
        outgoing.clear();
        discovered.clear();
        advertising = null;
        discovery = null;
    }

    private static void cleanup(Runnable action) {
        try {
            action.run();
        } catch (RuntimeException ex) {
            android.util.Log.w("NearbyConnections", "Nearby cleanup failed", ex);
        }
    }

    public void submit(int operation, int command, String endpoint, String name, long request, byte[] bytes) {
        main.post(() -> {
            if (closed) return;
            try {
                if (client == null) {
                    int status = GoogleApiAvailability.getInstance().isGooglePlayServicesAvailable(context);
                    if (status != ConnectionResult.SUCCESS) {
                        complete(operation, NearbyError.SERVICE_UNAVAILABLE, status, "Google Play services unavailable");
                        return;
                    }
                    client = Nearby.getConnectionsClient(context);
                }
                if ((command == NearbyCommand.START_ADVERTISING || command == NearbyCommand.START_DISCOVERY ||
                        command == NearbyCommand.REQUEST_CONNECTION) && missingPermissions(context).length != 0) {
                    complete(operation, NearbyError.PERMISSION_DENIED, 0, "Nearby permissions are required");
                    return;
                }
                switch (command) {
                    case NearbyCommand.START_ADVERTISING: startAdvertising(operation, name); break;
                    case NearbyCommand.STOP_ADVERTISING:
                        client.stopAdvertising();
                        advertising = null;
                        complete(operation, 0, 0, null);
                        break;
                    case NearbyCommand.START_DISCOVERY: startDiscovery(operation); break;
                    case NearbyCommand.STOP_DISCOVERY: stopDiscovery(operation); break;
                    case NearbyCommand.REQUEST_CONNECTION: requestConnection(operation, endpoint, name); break;
                    case NearbyCommand.ACCEPT_CONNECTION: respond(operation, request, true); break;
                    case NearbyCommand.REJECT_CONNECTION: respond(operation, request, false); break;
                    case NearbyCommand.SEND_BYTES: send(operation, endpoint, bytes); break;
                    case NearbyCommand.DISCONNECT: disconnect(operation, endpoint); break;
                    default: complete(operation, NearbyError.INVALID_STATE, 0, "Unknown command");
                }
            } catch (RuntimeException ex) {
                fail(operation, ex);
            }
        });
    }

    private void startAdvertising(int operation, String name) {
        if (advertising != null) {
            complete(operation, NearbyError.INVALID_STATE, 0, "Advertising is already active");
            return;
        }
        ConnectionLifecycleCallback callback = lifecycle(null);
        advertising = callback;
        run(operation, () -> client.startAdvertising(name, service, callback,
                new AdvertisingOptions.Builder().setStrategy(strategy).build()),
                () -> { if (advertising == callback) advertising = null; });
    }

    private void startDiscovery(int operation) {
        if (discovery != null) {
            complete(operation, NearbyError.INVALID_STATE, 0, "Discovery is already active");
            return;
        }
        EndpointDiscoveryCallback callback = new EndpointDiscoveryCallback() {
            @Override public void onEndpointFound(String endpoint, DiscoveredEndpointInfo info) {
                if (closed || discovery != this || !service.equals(info.getServiceId())) return;
                discovered.add(endpoint);
                enqueue(NearbyMessage.makeFound(endpoint, info.getEndpointName()));
            }

            @Override public void onEndpointLost(String endpoint) {
                if (closed || discovery != this || !discovered.remove(endpoint)) return;
                enqueue(NearbyMessage.makeLost(endpoint));
            }
        };
        discovery = callback;
        run(operation, () -> client.startDiscovery(service, callback,
                new DiscoveryOptions.Builder().setStrategy(strategy).build()), () -> {
            if (discovery == callback) {
                discovery = null;
                clearDiscovery();
            }
        });
    }

    private void stopDiscovery(int operation) {
        client.stopDiscovery();
        discovery = null;
        clearDiscovery();
        complete(operation, 0, 0, null);
    }

    private void clearDiscovery() {
        String[] endpoints = discovered.toArray(new String[0]);
        discovered.clear();
        for (String endpoint : endpoints) enqueue(NearbyMessage.makeLost(endpoint));
    }

    private void requestConnection(int operation, String endpoint, String name) {
        if (peers.containsKey(endpoint) || outgoing.containsKey(endpoint)) {
            complete(operation, NearbyError.INVALID_STATE, 0, "Connection already pending or established");
            return;
        }
        if (!discovered.contains(endpoint)) {
            complete(operation, NearbyError.ENDPOINT_NOT_FOUND, 0, "Endpoint is no longer discovered");
            return;
        }
        ConnectionLifecycleCallback callback = lifecycle(endpoint);
        outgoing.put(endpoint, callback);
        run(operation, () -> client.requestConnection(name, endpoint, callback),
                () -> outgoing.remove(endpoint, callback));
    }

    private ConnectionLifecycleCallback lifecycle(String requestedEndpoint) {
        return new ConnectionLifecycleCallback() {
            @Override public void onConnectionInitiated(String endpoint, ConnectionInfo info) {
                if (closed || peers.containsKey(endpoint)) return;
                if (requestedEndpoint == null ? advertising != this : outgoing.get(endpoint) != this) return;
                outgoing.remove(endpoint, this);
                Peer peer = new Peer(this, ++nextRequest);
                peers.put(endpoint, peer);
                requests.put(peer.request, endpoint);
                enqueue(NearbyMessage.makeInitiated(endpoint, peer.request, info.getEndpointName(),
                        info.getAuthenticationDigits(), info.isIncomingConnection()));
            }

            @Override public void onConnectionResult(String endpoint, ConnectionResolution resolution) {
                if (closed) return;
                int status = resolution.getStatus().getStatusCode();
                Peer peer = peers.get(endpoint);
                if (peer == null || peer.lifecycle != this) {
                    if (outgoing.remove(endpoint, this) && status != ConnectionsStatusCodes.STATUS_OK) {
                        publishResult(endpoint, 0, status);
                    }
                    return;
                }
                requests.remove(peer.request);
                peer.connected = status == ConnectionsStatusCodes.STATUS_OK;
                if (!peer.connected) peers.remove(endpoint);
                publishResult(endpoint, peer.request, status);
            }

            @Override public void onDisconnected(String endpoint) {
                if (closed) return;
                Peer peer = peers.get(endpoint);
                if (peer != null && peer.lifecycle == this) {
                    peers.remove(endpoint);
                    publishEnded(endpoint, peer);
                } else if (outgoing.remove(endpoint, this)) {
                    publishResult(endpoint, 0, ConnectionsStatusCodes.STATUS_ERROR);
                }
            }
        };
    }

    private void publishResult(String endpoint, long request, int status) {
        int result = status == ConnectionsStatusCodes.STATUS_OK ? NearbyConnectionStatus.CONNECTED :
                status == ConnectionsStatusCodes.STATUS_CONNECTION_REJECTED ? NearbyConnectionStatus.REJECTED :
                NearbyConnectionStatus.FAILED;
        enqueue(NearbyMessage.makeResult(endpoint, request, result, status));
    }

    private void publishEnded(String endpoint, Peer peer) {
        requests.remove(peer.request);
        if (peer.connected) {
            enqueue(NearbyMessage.makeDisconnected(endpoint));
        } else {
            publishResult(endpoint, peer.request, ConnectionsStatusCodes.STATUS_ERROR);
        }
    }

    private void respond(int operation, long request, boolean accept) {
        String endpoint = requests.remove(request);
        if (endpoint == null) {
            complete(operation, NearbyError.INVALID_STATE, 0, "Connection request is no longer pending");
            return;
        }
        Peer peer = peers.get(endpoint);
        peer.approved = accept;
        run(operation,
                () -> accept ? client.acceptConnection(endpoint, payloadCallback(peer)) : client.rejectConnection(endpoint),
                () -> {
                    if (peers.remove(endpoint, peer)) {
                        cleanup(() -> client.disconnectFromEndpoint(endpoint));
                        publishEnded(endpoint, peer);
                    }
                });
    }

    private PayloadCallback payloadCallback(Peer peer) {
        return new PayloadCallback() {
            @Override public void onPayloadReceived(String endpoint, Payload payload) {
                if (closed || peers.get(endpoint) != peer || !peer.approved || payload.getType() != Payload.Type.BYTES) return;
                byte[] bytes = payload.asBytes();
                if (bytes == null) return;
                if (!enqueue(NearbyMessage.makeBytes(endpoint, bytes.clone())) && !closed) {
                    peers.remove(endpoint);
                    cleanup(() -> client.disconnectFromEndpoint(endpoint));
                    publishEnded(endpoint, peer);
                    enqueue(NearbyMessage.makeOverflow(endpoint));
                }
            }

            @Override public void onPayloadTransferUpdate(String endpoint, PayloadTransferUpdate update) { }
        };
    }

    private void send(int operation, String endpoint, byte[] data) {
        Peer peer = peers.get(endpoint);
        if (peer == null || !peer.connected) {
            complete(operation, NearbyError.INVALID_STATE, 0, "Endpoint is not connected");
        } else if (data.length > ConnectionsClient.MAX_BYTES_DATA_SIZE) {
            complete(operation, NearbyError.PAYLOAD_TOO_LARGE, 0, "Byte payload is too large");
        } else {
            run(operation, () -> client.sendPayload(endpoint, Payload.fromBytes(data)), () -> { });
        }
    }

    private void disconnect(int operation, String endpoint) {
        Peer peer = peers.get(endpoint);
        if (peer == null && !outgoing.containsKey(endpoint)) {
            complete(operation, NearbyError.ENDPOINT_NOT_FOUND, 0, "Endpoint has no connection");
            return;
        }
        client.disconnectFromEndpoint(endpoint);
        outgoing.remove(endpoint);
        peers.remove(endpoint);
        if (peer != null) publishEnded(endpoint, peer);
        else publishResult(endpoint, 0, ConnectionsStatusCodes.STATUS_ERROR);
        complete(operation, 0, 0, null);
    }

    private void run(int operation, Supplier<Task<Void>> action, Runnable onFailure) {
        try {
            action.get().addOnCompleteListener(callbacks, task -> {
                if (closed) return;
                if (task.isSuccessful()) {
                    complete(operation, 0, 0, null);
                } else {
                    onFailure.run();
                    fail(operation, task.getException());
                }
            });
        } catch (RuntimeException ex) {
            onFailure.run();
            fail(operation, ex);
        }
    }

    private void fail(int operation, Exception ex) {
        int status = ex instanceof ApiException ? ((ApiException) ex).getStatusCode() : 0;
        int error = NearbyError.NATIVE_FAILURE;
        if (ex instanceof SecurityException) error = NearbyError.PERMISSION_DENIED;
        switch (status) {
            case ConnectionsStatusCodes.MISSING_PERMISSION_NEARBY_WIFI_DEVICES:
            case ConnectionsStatusCodes.MISSING_PERMISSION_BLUETOOTH:
            case ConnectionsStatusCodes.MISSING_PERMISSION_BLUETOOTH_ADMIN:
            case ConnectionsStatusCodes.MISSING_PERMISSION_ACCESS_WIFI_STATE:
            case ConnectionsStatusCodes.MISSING_PERMISSION_CHANGE_WIFI_STATE:
            case ConnectionsStatusCodes.MISSING_PERMISSION_ACCESS_COARSE_LOCATION:
            case ConnectionsStatusCodes.MISSING_PERMISSION_ACCESS_FINE_LOCATION:
            case ConnectionsStatusCodes.MISSING_PERMISSION_BLUETOOTH_SCAN:
            case ConnectionsStatusCodes.MISSING_PERMISSION_BLUETOOTH_ADVERTISE:
            case ConnectionsStatusCodes.MISSING_PERMISSION_BLUETOOTH_CONNECT:
                error = NearbyError.PERMISSION_DENIED;
                break;
            case ConnectionsStatusCodes.STATUS_ENDPOINT_UNKNOWN:
                error = NearbyError.ENDPOINT_NOT_FOUND;
                break;
            case ConnectionsStatusCodes.STATUS_ALREADY_CONNECTED_TO_ENDPOINT:
            case ConnectionsStatusCodes.STATUS_ALREADY_ADVERTISING:
            case ConnectionsStatusCodes.STATUS_ALREADY_DISCOVERING:
            case ConnectionsStatusCodes.STATUS_ALREADY_HAVE_ACTIVE_STRATEGY:
            case ConnectionsStatusCodes.STATUS_NOT_CONNECTED_TO_ENDPOINT:
            case ConnectionsStatusCodes.STATUS_OUT_OF_ORDER_API_CALL:
                error = NearbyError.INVALID_STATE;
                break;
        }
        complete(operation, error, status, ex == null ? "Nearby operation canceled" : ex.toString());
    }

    private void complete(int operation, int error, int status, String message) {
        enqueue(NearbyMessage.makeCompleted(operation, error, status, message));
    }
}
