using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using SampAccountManager.Core;

namespace SampAccountManager.Services;

/// <summary>
/// Implementare proprie a protocolului WireGuard (Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s),
/// folosind driverul Wintun direct — fara wireguard.exe si fara serviciile WireGuard.
/// Fiecare instanta = un tunel pentru o sesiune, deci IP de iesire diferit per cont.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WireGuardTunnel : IDisposable
{
    private sealed class Options
    {
        public string AdapterName = "";
        public byte[] PrivateKey = Array.Empty<byte>();
        public byte[] PublicKey = Array.Empty<byte>();
        public byte[] ServerKey = Array.Empty<byte>();
        public IPEndPoint Endpoint = new(IPAddress.None, 0);
        public string LocalIp = "";
        public string ServerIp = "";
        public Action<string> Log = _ => { };
    }

    private readonly Options _o;
    private readonly UdpClient _udp = new(AddressFamily.InterNetwork);
    private readonly object _gate = new();
    private IntPtr _adapter, _session;
    private uint _ourIndex, _serverIndex;
    private byte[] _ephemeralPrivate = Array.Empty<byte>();
    private byte[] _ephemeralPublic = Array.Empty<byte>();
    private byte[] _ck = Array.Empty<byte>();
    private byte[] _hash = Array.Empty<byte>();
    private byte[]? _sendKey, _receiveKey;
    private ulong _sendCounter, _receiveCounter;
    private bool _receivedAny;
    private long _taiSeconds;
    private int _taiNanos;
    private DateTime _lastHandshake = DateTime.MinValue, _lastHandshakeSent = DateTime.MinValue,
        _lastSent = DateTime.MinValue, _lastReceived = DateTime.MinValue;
    private volatile bool _running, _ready;
    private Thread? _udpThread, _wintunThread, _timerThread;
    private readonly ManualResetEventSlim _handshakeDone = new(false);

    private static readonly byte[] BasePoint = new byte[32] { 9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    public string LocalIp => _o.LocalIp;
    public uint InterfaceIndex { get; private set; }
    public bool IsReady => _ready;

    private WireGuardTunnel(Options o) => _o = o;

    public static WireGuardTunnel Start(string adapterName, string privateKeyBase64, string peerPublicBase64,
        string endpointIp, int endpointPort, string localIp, string serverIp, Action<string> log)
    {
        var o = new Options
        {
            AdapterName = adapterName,
            PrivateKey = Convert.FromBase64String(privateKeyBase64),
            PublicKey = X25519.ScalarMult(Convert.FromBase64String(privateKeyBase64), BasePoint),
            ServerKey = Convert.FromBase64String(peerPublicBase64),
            Endpoint = new IPEndPoint(IPAddress.Parse(endpointIp), endpointPort),
            LocalIp = localIp,
            ServerIp = serverIp,
            Log = log,
        };
        var t = new WireGuardTunnel(o);
        try { t.Initialize(); }
        catch { t.Dispose(); throw; } // adapter/sesiune/socket partial create -> nu le lasam orfane
        return t;
    }

    private void Initialize()
    {
        // IP-ul fizic trebuie aflat inainte de adaugarea rutei prin Wintun,
        // altfel sistemul ar alege chiar interfata nou-creata.
        var physicalIp = FindPhysicalIp(_o.Endpoint.Address);
        _udp.Client.Bind(new IPEndPoint(physicalIp, 0));
        _udp.Connect(_o.Endpoint);

        var created = WintunNative.WintunCreateAdapter(_o.AdapterName, "WireGuard", IntPtr.Zero);
        if (created == IntPtr.Zero) throw new InvalidOperationException($"WintunCreateAdapter a esuat: {Marshal.GetLastWin32Error()}");
        _adapter = created;
        _session = WintunNative.WintunStartSession(_adapter, 0x800000);
        if (_session == IntPtr.Zero) throw new InvalidOperationException($"WintunStartSession a esuat: {Marshal.GetLastWin32Error()}");

        ConfigureAdapter();
        _ourIndex = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        _running = true;
        _udpThread = new Thread(UdpLoop) { IsBackground = true, Name = "wg-udp-" + _o.AdapterName };
        _wintunThread = new Thread(WintunLoop) { IsBackground = true, Name = "wg-wintun-" + _o.AdapterName };
        _timerThread = new Thread(TimerLoop) { IsBackground = true, Name = "wg-timer-" + _o.AdapterName };
        _udpThread.Start(); _wintunThread.Start(); _timerThread.Start();

        // Asteptam handshake-ul ca Start() sa poata raporta succes/eroare reala.
        // La esec demontam tunelul: altfel raman thread-uri si adaptoare Wintun orfane.
        try
        {
            if (!_handshakeDone.Wait(TimeSpan.FromSeconds(20)))
                throw new InvalidOperationException("Handshake-ul WireGuard cu serverul PIA nu a reusit in 20 de secunde.");
            if (!_ready) throw new InvalidOperationException("Serverul PIA a refuzat handshake-ul WireGuard.");
        }
        catch
        {
            Dispose();
            throw;
        }
        _o.Log($"WireGuard intern activ: {_o.LocalIp} -> {_o.Endpoint} (fara wireguard.exe).");
    }

    private static IPAddress FindPhysicalIp(IPAddress destination)
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Connect(new IPEndPoint(destination, 1337));
        var local = ((IPEndPoint)probe.LocalEndPoint!).Address;
        return local.Equals(IPAddress.Any) ? IPAddress.Loopback : local;
    }

    private void ConfigureAdapter()
    {
        var name = _o.AdapterName;
        // Wintun e o legatura point-to-point: DAD-ul nu se poate finaliza, asa ca
        // adresa ramane "Tentative" si Windows refuza bind() la ea (10049).
        RunNet("interface", "ipv4", "set", "interface", name, "dadtransmits=0");
        RunNet("interface", "ipv4", "set", "address", $"name={name}", "static", _o.LocalIp, "255.255.255.255");
        RunNet("interface", "ipv4", "set", "subinterface", name, "mtu=1420", "store=persistent");
        // PIA's wintun.dll nu raporteaza corect LUID-ul, deci folosim API-ul Windows.
        var ifIndex = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => n.Name == name)?.GetIPProperties().GetIPv4Properties()?.Index ?? 0;
        InterfaceIndex = (uint)ifIndex;
        if (ifIndex != 0)
        {
            RunRoute("add", _o.ServerIp, "mask", "255.255.255.255", "0.0.0.0", "if", ifIndex.ToString(), "metric", "5");
        }
        else
        {
            RunNet("interface", "ipv4", "add", "route", _o.ServerIp + "/32", $"interface={name}", "metric=5");
        }
    }

    private static void RunNet(params string[] args)
    {
        var psi = new ProcessStartInfo("netsh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        _ = p?.StandardOutput.ReadToEnd();
        p?.WaitForExit(10000);
    }

    private static void RunRoute(params string[] args)
    {
        var psi = new ProcessStartInfo("route.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        _ = p?.StandardOutput.ReadToEnd();
        p?.WaitForExit(10000);
    }

    // --------------------------------------------------------------- handshake
    private byte[] BuildInitiation()
    {
        lock (_gate)
        {
            var ck = Blake2s.Hash(WireGuardCrypto.Construction);
            var hash = Blake2s.Hash(WireGuardCrypto.Concat(Blake2s.Hash(WireGuardCrypto.Concat(ck, WireGuardCrypto.Identifier)), _o.ServerKey));
            _ephemeralPrivate = RandomNumberGenerator.GetBytes(32);
            _ephemeralPrivate[0] &= 248; _ephemeralPrivate[31] &= 127; _ephemeralPrivate[31] |= 64;
            _ephemeralPublic = X25519.ScalarMult(_ephemeralPrivate, BasePoint);
            hash = Blake2s.Hash(WireGuardCrypto.Concat(hash, _ephemeralPublic));

            var (ck1, key1) = WireGuardCrypto.Kdf2(ck, _ephemeralPublic);
            ck = ck1;
            var shared = X25519.ScalarMult(_ephemeralPrivate, _o.ServerKey);
            var (ck2, key2) = WireGuardCrypto.Kdf2(ck, shared);
            ck = ck2;
            var encStatic = WireGuardCrypto.AeadEncrypt(key2, 0, _o.PublicKey, hash);
            hash = Blake2s.Hash(WireGuardCrypto.Concat(hash, encStatic));

            var staticShared = X25519.ScalarMult(_o.PrivateKey, _o.ServerKey);
            var (ck3, key3) = WireGuardCrypto.Kdf2(ck, staticShared);
            ck = ck3;
            var tai = WireGuardCrypto.Tai64Now(ref _taiSeconds, ref _taiNanos);
            var encTimestamp = WireGuardCrypto.AeadEncrypt(key3, 0, tai, hash);
            hash = Blake2s.Hash(WireGuardCrypto.Concat(hash, encTimestamp));

            _ck = ck;
            _hash = hash;

            var msg = new byte[148];
            msg[0] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(4, 4), _ourIndex);
            _ephemeralPublic.CopyTo(msg, 8);
            encStatic.CopyTo(msg, 40);
            encTimestamp.CopyTo(msg, 88);
            WireGuardCrypto.Mac1(msg.AsSpan(0, 116), _o.ServerKey).CopyTo(msg, 116);
            return msg;
        }
    }

    private bool ProcessResponse(byte[] msg)
    {
        if (msg.Length < 92 || msg[0] != 2) return false;
        var receiverIndex = BinaryPrimitives.ReadUInt32LittleEndian(msg.AsSpan(8, 4));
        if (receiverIndex != _ourIndex) return false;
        var serverEphemeral = msg.AsSpan(12, 32).ToArray();
        var encNothing = msg.AsSpan(44, 16).ToArray();

        lock (_gate)
        {
            _hash = Blake2s.Hash(WireGuardCrypto.Concat(_hash, serverEphemeral));
            var ck = WireGuardCrypto.Hmac(_ck, serverEphemeral);
            ck = WireGuardCrypto.Hmac(ck, new byte[] { 1 });
            ck = WireGuardCrypto.Hmac(ck, X25519.ScalarMult(_ephemeralPrivate, serverEphemeral));
            ck = WireGuardCrypto.Hmac(ck, new byte[] { 1 });
            ck = WireGuardCrypto.Hmac(ck, X25519.ScalarMult(_o.PrivateKey, serverEphemeral));
            ck = WireGuardCrypto.Hmac(ck, new byte[] { 1 });
            // RFC WireGuard: temp = HMAC(ck, psk); ck = HMAC(temp, 1);
            // temp2 si key se deriva din temp, NU din ck-ul nou!
            var temp = WireGuardCrypto.Hmac(ck, WireGuardCrypto.ZeroPsk);
            ck = WireGuardCrypto.Hmac(temp, new byte[] { 1 });
            var temp2 = WireGuardCrypto.Hmac(temp, WireGuardCrypto.Concat(ck, new byte[] { 2 }));
            var key = WireGuardCrypto.Hmac(temp, WireGuardCrypto.Concat(temp2, new byte[] { 3 }));
            _hash = Blake2s.Hash(WireGuardCrypto.Concat(_hash, temp2));

            var empty = WireGuardCrypto.AeadDecrypt(key, 0, encNothing, _hash);
            if (empty is null || empty.Length != 0) return false;
            _hash = Blake2s.Hash(WireGuardCrypto.Concat(_hash, encNothing));

            var (send, receive) = WireGuardCrypto.DeriveTransportKeys(ck);
            _sendKey = send;
            _receiveKey = receive;
            _sendCounter = 0;
            _receiveCounter = 0;
            _receivedAny = false;
            _serverIndex = BinaryPrimitives.ReadUInt32LittleEndian(msg.AsSpan(4, 4));
            _lastHandshake = DateTime.UtcNow;
            _ready = true;
        }
        try { _handshakeDone.Set(); } catch (ObjectDisposedException) { return false; }
        _o.Log("WireGuard: handshake completat cu serverul PIA.");
        return true;
    }

    /// <summary>Trimite un datagrama fara a lasa o exceptie sa ucida procesul cand tunelul se demonteaza.</summary>
    private bool TrySend(byte[] packet)
    {
        try
        {
            _udp.Send(packet, packet.Length);
            return true;
        }
        catch (ObjectDisposedException)
        {
            // Dispose() a inchis socketul in timp ce TimerLoop/WintunLoop trimiteau: iesire normala.
            _running = false;
            return false;
        }
        catch (SocketException ex)
        {
            if (_running) _o.Log($"WireGuard: eroare socket la trimitere ({ex.SocketErrorCode}): {ex.Message}");
            return false;
        }
    }

    private void SendHandshake()
    {
        var msg = BuildInitiation();
        if (!TrySend(msg)) return;
        var now = DateTime.UtcNow;
        _lastSent = now;
        _lastHandshakeSent = now;
        _o.Log($"WireGuard: handshake initiation trimis ({msg.Length} octeti) catre {_o.Endpoint}.");
    }

    // --------------------------------------------------------------- data path
    private void SendData(byte[] plaintext)
    {
        byte[] key;
        ulong counter;
        uint serverIndex;
        // Cheia, nonce-ul si indexul trebuie citite in ACEEASI sectiune critica:
        // altfel doua thread-uri pot folosi acelasi (key, nonce) sau un counter de la rekey.
        lock (_gate)
        {
            if (_sendKey == null) return;
            key = _sendKey;
            counter = ++_sendCounter;
            serverIndex = _serverIndex;
        }
        var encrypted = WireGuardCrypto.AeadEncrypt(key, counter, plaintext, Array.Empty<byte>());
        var packet = new byte[16 + encrypted.Length];
        packet[0] = 4;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), serverIndex);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(8, 8), counter);
        encrypted.CopyTo(packet, 16);
        if (!TrySend(packet)) return;
        _lastSent = DateTime.UtcNow;
    }

    private void HandleUdp(byte[] msg)
    {
        if (msg.Length == 0) return;
        if (msg[0] == 2)
        {
            var ok = ProcessResponse(msg);
            if (!ok) _o.Log($"WireGuard: raspuns respins ({msg.Length} octeti) — index sau AEAD invalid.");
            return;
        }
        if (msg[0] == 3)
        {
            _o.Log("WireGuard: serverul a cerut cookie (mac2); raspunsul e ignorat.");
            return;
        }
        // Transportul cu payload gol (keepalive) are doar headerul de 16 octeti.
        if (msg[0] != 4 || msg.Length < 16) return;

        var receiverIndex = BinaryPrimitives.ReadUInt32LittleEndian(msg.AsSpan(4, 4));
        if (receiverIndex != _ourIndex) return;
        var counter = BinaryPrimitives.ReadUInt64LittleEndian(msg.AsSpan(8, 8));
        byte[]? key;
        ulong last;
        lock (_gate) { key = _receiveKey; last = _receiveCounter; }
        // Primul pachet are counter = 0: _receivedAny il deosebeste de "niciun pachet".
        if (key == null || (_receivedAny && counter <= last)) return;
        var plain = WireGuardCrypto.AeadDecrypt(key, counter, msg.AsSpan(16).ToArray(), Array.Empty<byte>());
        if (plain == null) return;
        lock (_gate) { _receiveCounter = counter; _receivedAny = true; }
        _lastReceived = DateTime.UtcNow;
        WriteToWintun(plain);
    }

    private void WriteToWintun(byte[] packet)
    {
        if (_session == IntPtr.Zero) return;
        var ptr = WintunNative.WintunAllocateSendPacket(_session, (uint)packet.Length);
        if (ptr == IntPtr.Zero) return;
        Marshal.Copy(packet, 0, ptr, packet.Length);
        WintunNative.WintunSendPacket(_session, ptr);
    }

    // --------------------------------------------------------------- threads
    private void UdpLoop()
    {
        while (_running)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                var data = _udp.Receive(ref remote);
                HandleUdp(data);
            }
            catch (SocketException) { Thread.Sleep(20); }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex)
            {
                if (_running) _o.Log($"WireGuard: eroare in bucla UDP: {ex.GetType().Name}: {ex.Message}");
                return;
            }
        }
    }

    private void WintunLoop()
    {
        var buffer = new byte[65535];
        while (_running)
        {
            var session = _session; // copie locala: Dispose poate pune _session = 0 intre apeluri
            if (session == IntPtr.Zero) return;
            try
            {
                var ptr = WintunNative.WintunReceivePacket(session, out var size);
                if (ptr == IntPtr.Zero)
                {
                    Thread.Sleep(5);
                    continue;
                }
                try
                {
                    if (size > 0 && size <= buffer.Length)
                    {
                        Marshal.Copy(ptr, buffer, 0, (int)size);
                        SendData(buffer.AsSpan(0, (int)size).ToArray());
                    }
                }
                finally { WintunNative.WintunReleaseReceivePacket(session, ptr); }
            }
            catch (Exception ex)
            {
                if (_running) _o.Log($"WireGuard: eroare in bucla Wintun: {ex.GetType().Name}: {ex.Message}");
                return;
            }
        }
    }

    private void TimerLoop()
    {
        while (_running)
        {
            try
            {
                Thread.Sleep(500);
                if (!_running) return;
                var now = DateTime.UtcNow;
                lock (_gate)
                {
                    if (!_ready)
                    {
                        // Retransmitem la 5 s de la ULTIMA initiere, nu de la handshake-ul reusit:
                        // _lastHandshake e MinValue inainte de primul raspuns -> altfel inundam PIA.
                        if (now - _lastHandshakeSent > TimeSpan.FromSeconds(5)) SendHandshake();
                        continue;
                    }
                    if (now - _lastSent > TimeSpan.FromSeconds(10)) SendData(Array.Empty<byte>());
                    if (now - _lastHandshake > TimeSpan.FromMinutes(2)) { _ready = false; SendHandshake(); }
                }
            }
            catch (Exception ex)
            {
                // O exceptie pe un thread neetichetat ar termina intreg procesul.
                if (_running) _o.Log($"WireGuard: eroare in timer: {ex.GetType().Name}: {ex.Message}");
                return;
            }
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _handshakeDone.Set(); } catch (ObjectDisposedException) { }
        // Asteptam thread-urile inainte de a elibera handle-urile native si socketul:
        // altfel P/Invoke poate lucra cu _session = 0 -> AccessViolationException (neprinsa in C#).
        foreach (var t in new[] { _timerThread, _wintunThread, _udpThread })
        {
            if (t == null || t == Thread.CurrentThread) continue;
            try { t.Join(TimeSpan.FromMilliseconds(700)); } catch { }
        }
        try { _udp.Close(); } catch { }
        if (_session != IntPtr.Zero) { WintunNative.WintunEndSession(_session); _session = IntPtr.Zero; }
        if (_adapter != IntPtr.Zero)
        {
            WintunNative.WintunCloseAdapter(_adapter);
            _adapter = IntPtr.Zero;
        }
        _handshakeDone.Dispose();
    }
}
