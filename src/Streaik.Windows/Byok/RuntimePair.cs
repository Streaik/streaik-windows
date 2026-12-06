using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Streaik.Client;

namespace Streaik.Windows;

internal sealed class RuntimePair(string? distributionPath = null) : IDisposable
{
    private readonly ConcurrentDictionary<int, Process> _children = new();
    private SafeFileHandle? _job;
    private (Uri Gateway, Uri? Agents)? _endpoints;
    private HttpClient? _client;
    public HttpClient Client => _client ?? throw new InvalidOperationException("Runtimes are not started.");
    internal Uri? GatewayUrl => _endpoints?.Gateway;
    internal Uri? AgentsUrl => _endpoints?.Agents;

    public async Task<(Uri Gateway, Uri? Agents)> StartAsync(CancellationToken token, bool startAgents = true)
    {
        if (_endpoints is { } existing && (existing.Agents is not null) == startAgents && _children.Values.All(p => !p.HasExited)) return existing;
        Stop();

        var gateway = Find("Gateway", "streaik.Gateway.Windows.exe");
        var agents = startAgents ? Find("Agents", "Streaik.Agents.Windows.exe") : null;
        var emptyKeys = Path.Combine(Path.GetDirectoryName(gateway)!, "desktop-empty-headers.json");
        if (!File.Exists(emptyKeys) || File.ReadAllText(emptyKeys).Trim() != "{}")
            throw new ClientFailure("The bundled Gateway is missing its empty desktop key configuration. Re-extract the BYOK distribution.");

        // Keep both ephemeral port reservations until the binaries are ready to launch. They
        // are checked against process ownership on every new connection after being released.
        using var r1 = Reserve();
        using var r2 = startAgents ? Reserve() : null;
        var gatewayPort = ((IPEndPoint)r1.LocalEndpoint).Port;
        var agentsPort = r2 is null ? 0 : ((IPEndPoint)r2.LocalEndpoint).Port;
        var gatewayUri = Loopback(gatewayPort);
        var agentsUri = r2 is null ? null : Loopback(agentsPort);
        try
        {
            _job = CreateJobObject(0, null);
            var limits = new JobLimits { Basic = new() { LimitFlags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            if (_job.IsInvalid || !SetInformationJobObject(_job, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>()))
                throw new Win32Exception();

            _client = new(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(2), ConnectCallback = ConnectOwnedAsync,
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15)
            }) { Timeout = Timeout.InfiniteTimeSpan };

            r1.Stop();
            var gatewayProcess = Launch(gateway, gatewayPort, $"--Local:ProviderHeadersFile={emptyKeys}");
            await WaitAsync(gatewayProcess, gatewayUri, "Gateway", token);
            if (agentsUri is not null && agents is not null && r2 is not null)
            {
                r2.Stop();
                var agentsProcess = Launch(agents, agentsPort, $"--StreaikAgents:GatewayEndpoint={gatewayUri.AbsoluteUri}");
                await WaitAsync(agentsProcess, agentsUri, "Agents", token);
            }
            return (_endpoints = (gatewayUri, agentsUri)).Value;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        _endpoints = null;
        _client?.Dispose();
        _client = null;
        _job?.Dispose(); // also runs on abnormal parent exit when Windows closes the job handle
        _job = null;
        foreach (var child in _children.Values) child.Dispose();
        _children.Clear();
    }

    public void Dispose() => Stop();

    private Process Launch(string path, int port, string configuration)
    {
        var start = new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add($"--Local:Port={port}");
        start.ArgumentList.Add(configuration);
        var process = Process.Start(start) ?? throw new ClientFailure("Could not start a bundled runtime.");
        if (!AssignProcessToJobObject(_job!, process.SafeHandle))
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
            throw new ClientFailure("Windows did not allow Streaik to supervise the bundled runtime.");
        }
        _children[port] = process;
        return process;
    }

    private async Task WaitAsync(Process process, Uri root, string name, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(40))
        {
            token.ThrowIfCancellationRequested();
            if (process.HasExited) throw new ClientFailure($"The bundled {name} exited (code {process.ExitCode}). Check the distribution and try again.");
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                using var response = await Client.GetAsync(new Uri(root, "healthz"), HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                if (response.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            await Task.Delay(200, token);
        }
        throw new ClientFailure($"The bundled {name} did not become ready. Retry from Settings → Routes.");
    }

    private async ValueTask<Stream> ConnectOwnedAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var port = context.DnsEndPoint.Port;
        if (context.DnsEndPoint.Host != "127.0.0.1" || !_children.TryGetValue(port, out var child) || child.HasExited)
            throw new IOException("The bundled runtime is not running.");
        var pid = child.Id;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, token);
            if (!OwnsConnection(port, ((IPEndPoint)socket.LocalEndPoint!).Port, pid))
                throw new IOException("The local connection does not belong to the bundled runtime.");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private static bool OwnsConnection(int servicePort, int clientPort, int pid)
    {
        // MIB_TCPROW_OWNER_PID for IPv4: state, local address/port, remote address/port, PID.
        uint size = 0;
        _ = GetExtendedTcpTable(0, ref size, false, 2, 4, 0);
        for (var i = 0; i < 3 && size > 0; i++)
        {
            var table = Marshal.AllocHGlobal(checked((int)size));
            try
            {
                var result = GetExtendedTcpTable(table, ref size, false, 2, 4, 0);
                if (result == 122) continue;
                if (result != 0) return false;
                var count = Marshal.ReadInt32(table);
                for (var row = 0; row < count; row++)
                {
                    var offset = 4 + row * 24;
                    if (Marshal.ReadInt32(table, offset + 20) == pid
                        && Port(Marshal.ReadInt16(table, offset + 8)) == servicePort
                        && Port(Marshal.ReadInt16(table, offset + 16)) == clientPort) return true;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(table); }
        }
        return false;
    }

    private static int Port(short networkOrder) => (ushort)IPAddress.NetworkToHostOrder(networkOrder);
    private static Uri Loopback(int port) => new($"http://127.0.0.1:{port}/");
    private static TcpListener Reserve() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return listener; }
    private string Find(string name, string file)
    {
        var path = Path.Combine(distributionPath ?? AppContext.BaseDirectory, "runtimes", name, file);
        return File.Exists(path) ? path : throw new ClientFailure($"Bundled {name} is missing. Stage the debug runtimes or launch the published BYOK distribution.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(nint table, ref uint size, bool order, uint family, int kind, uint reserved);
}
