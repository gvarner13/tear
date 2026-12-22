using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tear.Host;

/// <summary>A connection to tear that carries one frame per line.</summary>
internal sealed class HostChannel(Stream input, Stream output) : IDisposable
{
    private const string Fds = "TEAR_CHANNEL_FDS";
    private const string Address = "TEAR_CHANNEL_ADDR";
    private const string Socket = "TEAR_SOCKET";
    private const string Token = "TEAR_SOCKET_TOKEN";

    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _start;
    private int _end;

    /// <summary>
    /// Opens the channel tear named in the environment, in the protocol's order: descriptors, an
    /// address, a listening socket, then stdio. A variable that's set but can't be used is an
    /// error: falling through would end on stdio, where nobody is listening.
    /// </summary>
    public static HostChannel FromEnvironment(Func<string, string?> env)
    {
        if (env(Fds) is { } fds)
        {
            return Named(Fds, fds, () => OpenDescriptors(fds));
        }

        if (env(Address) is { } address)
        {
            return Named(Address, address, () => HostTarget.Parse(address) is HostTarget.Tcp tcp
                ? Connect(tcp, env)
                : throw new FormatException("not a loopback TCP address"));
        }

        if (env(Socket) is { } socket)
        {
            return Named(Socket, socket, () => Dial(socket, env("TEAR_HOST"), env(Token), env));
        }

        // stdout is the channel now, so the app's own printing must not reach it.
        var channel = new HostChannel(Console.OpenStandardInput(), Console.OpenStandardOutput());
        Console.SetOut(Console.Error);
        return channel;
    }

    /// <summary>Hides the channel from processes the app starts.</summary>
    public static void ForgetEnvironment()
    {
        foreach (var name in new[] { Fds, Address, Socket, Token })
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    /// <summary>Dials a listening tear and says hello.</summary>
    public static HostChannel Dial(string target, string? name, string? token, Func<string, string?> env)
    {
        var channel = Connect(HostTarget.Parse(target), env);
        try
        {
            channel.Write(System.Text.Encoding.UTF8.GetBytes(Hello(name, token)));
            return channel;
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    public static string Hello(string? name, string? token)
    {
        var w = new FrameWriter().Open('{').Next("v").Number(Protocol.Version).Next("hello").Text("host")
            .Next("name").Text(string.IsNullOrEmpty(name) ? "main" : name);
        if (!string.IsNullOrEmpty(token))
        {
            w.Next("token").Text(token);
        }

        return w.Close('}').Raw("\n").ToString();
    }

    /// <summary>The next line without its newline, skipping empty ones; null at the end of input.</summary>
    public byte[]? ReadLine()
    {
        var line = new MemoryStream();
        while (true)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            line.Write(_buffer, _start, (newline < 0 ? _end : newline) - _start);
            _start = newline < 0 ? _end : newline + 1;
            if (line.Length > Protocol.MaxFrameBytes)
            {
                throw new ProtocolException($"frame too large: a line exceeds {Protocol.MaxFrameBytes} bytes");
            }

            var ended = false;
            if (newline < 0)
            {
                _start = 0;
                _end = input.Read(_buffer, 0, _buffer.Length);
                ended = _end == 0;
                if (!ended)
                {
                    continue;
                }
            }

            var bytes = line.ToArray();
            if (bytes.Any(b => b is not ((byte)' ' or (byte)'\t' or (byte)'\r')))
            {
                return bytes;
            }

            if (ended)
            {
                return null;
            }

            line.SetLength(0);
        }
    }

    public void Write(byte[] line)
    {
        output.Write(line);
        output.Flush();
    }

    public void Dispose()
    {
        input.Dispose();
        output.Dispose();
    }

    private static HostChannel Named(string variable, string value, Func<HostChannel> open)
    {
        try
        {
            return open();
        }
        catch (Exception error) when (error is FormatException or IOException or SocketException or UnauthorizedAccessException or ArgumentException)
        {
            throw new IOException($"{variable} is \"{value}\", which this host can't use: {error.Message}", error);
        }
    }

    private static HostChannel OpenDescriptors(string value)
    {
        var parts = value.Split(',');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var read)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var write))
        {
            throw new FormatException("expected two descriptors, like 3,4");
        }

        return new HostChannel(Descriptor(read, FileAccess.Read), Descriptor(write, FileAccess.Write));
    }

    private static FileStream Descriptor(int fd, FileAccess access)
    {
        CloseOnExec(fd);
        return new FileStream(new SafeFileHandle(fd, ownsHandle: true), access, bufferSize: 0);
    }

    /// <summary>
    /// Keeps the app's child processes from inheriting the channel. FIOCLEX takes no third argument,
    /// so unlike fcntl it can be called without a variadic calling convention.
    /// </summary>
    private static void CloseOnExec(int fd)
    {
        if (OperatingSystem.IsLinux())
        {
            _ = Ioctl(fd, 0x5451);
        }
        else if (OperatingSystem.IsMacOS())
        {
            _ = Ioctl(fd, 0x2000_6601);
        }
    }

    [DllImport("libc", EntryPoint = "ioctl")]
    private static extern int Ioctl(int fd, nuint request);

    private static HostChannel Connect(HostTarget target, Func<string, string?> env)
    {
        var (family, protocol, address) = target switch
        {
            HostTarget.Tcp tcp => (tcp.Address.AddressFamily, ProtocolType.Tcp, (System.Net.EndPoint)tcp.Address),
            HostTarget.Unix unix => (AddressFamily.Unix, ProtocolType.Unspecified, new UnixDomainSocketEndPoint(unix.Path)),
            _ => throw new ArgumentException("unknown target", nameof(target)),
        };
        var socket = new System.Net.Sockets.Socket(family, SocketType.Stream, protocol);
        try
        {
            if (protocol == ProtocolType.Tcp)
            {
                socket.NoDelay = true;
            }

            var timeout = int.TryParse(env("TEAR_CONNECT_TIMEOUT_MS"), NumberStyles.None, CultureInfo.InvariantCulture, out var ms) && ms > 0
                ? ms
                : 10_000;
            using var cancel = new CancellationTokenSource(timeout);
            try
            {
                socket.ConnectAsync(address, cancel.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                throw new IOException($"no answer in {timeout} ms");
            }

            var stream = new NetworkStream(socket, ownsSocket: true);
            return new HostChannel(stream, stream);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
