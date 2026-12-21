using System.Diagnostics;
using System.IO.Ports;

namespace EitHost.Core.Hardware.Dds;

public sealed class DdsSerialPortTransport : IDdsSerialTransport, IDisposable
{
    private readonly object syncRoot = new();
    private readonly DdsSerialPortOptions options;
    private readonly Func<DdsSerialPortOptions, IConnection> createConnection;
    private IConnection? connection;
    private bool disposed;

    public DdsSerialPortTransport(DdsSerialPortOptions options)
        : this(options, static settings => new PortConnection(settings))
    {
    }

    internal DdsSerialPortTransport(DdsSerialPortOptions options, Func<DdsSerialPortOptions, IConnection> createConnection)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.createConnection = createConnection ?? throw new ArgumentNullException(nameof(createConnection));
    }

    public DdsSerialPortTransport(string portName)
        : this(new DdsSerialPortOptions(portName))
    {
    }

    public Task<byte[]> ExchangeAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        if (packet.IsEmpty)
        {
            throw new ArgumentException("DDS packet cannot be empty.", nameof(packet));
        }

        var bytes = packet.ToArray();
        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (syncRoot)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        connection ??= createConnection(options);
                        return connection.Exchange(bytes, cancellationToken);
                    }
                    catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        // A failed USB serial handle can still report IsOpen. Retire it under
                        // the same lock as I/O. Never replay a possibly executed command here.
                        var failed = connection;
                        connection = null;
                        try { failed?.Dispose(); }
                        catch (Exception closeError) when (closeError is IOException or InvalidOperationException or UnauthorizedAccessException)
                        {
                            error.Data["DDS port cleanup"] = closeError.ToString();
                        }
                        if (error is DdsPortUnavailableException) throw;
                        var command = bytes.Length > 1 ? ((DdsCommand)bytes[1]).ToString() : "?";
                        var detail = $"DDS {options.PortName} {command} 串口通信失败（0x{error.HResult:X8}）：{error.Message}";
                        if (error is TimeoutException) throw new TimeoutException(detail, error);
                        if (error is UnauthorizedAccessException) throw new UnauthorizedAccessException(detail, error);
                        throw new IOException(detail, error);
                    }
                }
            },
            cancellationToken);
    }

    public void Dispose()
    {
        lock (syncRoot)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            connection?.Dispose();
            connection = null;
        }
    }

    internal interface IConnection : IDisposable
    {
        byte[] Exchange(byte[] bytes, CancellationToken cancellationToken);
    }

    internal static void OpenPort(Action open, string portName, DdsCommand command)
    {
        // Only an error from Open itself proves that this packet was never sent.
        // The same Win32 code from a write/read must follow normal ACK recovery.
        try { open(); }
        catch (IOException error) when ((uint)error.HResult is 0x80070002 or 0x80070003 or 0x8007001F or 0x8007048F)
        {
            throw new DdsPortUnavailableException(portName, command, error);
        }
    }

    private sealed class PortConnection(DdsSerialPortOptions options) : IConnection
    {
        private readonly SerialPort port = new(options.PortName, options.BaudRate, Parity.None, DdsProtocolConstants.DataBits, StopBits.One)
        {
            Handshake = Handshake.None,
            WriteTimeout = options.WriteTimeoutMs,
            ReadTimeout = Math.Min(50, options.ResponseTimeoutMs)
        };

        public byte[] Exchange(byte[] bytes, CancellationToken cancellationToken)
        {
            if (!port.IsOpen) OpenPort(port.Open, port.PortName, bytes.Length > 1 ? (DdsCommand)bytes[1] : default);
            port.DiscardInBuffer();
            cancellationToken.ThrowIfCancellationRequested();
            port.Write(bytes, 0, bytes.Length);

            var parser = new DdsResponseStreamParser();
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < options.ResponseTimeoutMs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int value;
                try { value = port.ReadByte(); }
                catch (TimeoutException) { continue; }
                if (parser.Feed(checked((byte)value)) is { } response)
                    return response;
            }

            throw new TimeoutException($"No valid DDS protocol v2 response within {options.ResponseTimeoutMs} ms.");
        }

        public void Dispose()
        {
            // A stalled driver may still have unsent bytes when SerialPort closes.
            try { if (port.IsOpen) port.DiscardOutBuffer(); }
            finally { port.Dispose(); }
        }
    }
}

/// <summary>The configured port could not be opened. No packet was written.</summary>
public sealed class DdsPortUnavailableException : IOException
{
    internal DdsPortUnavailableException(string port, DdsCommand command, IOException error)
        : base($"DDS {port} {command} 串口通信失败（0x{error.HResult:X8}）：无法打开串口。{error.Message}", error)
    {
        HResult = error.HResult;
    }
}
