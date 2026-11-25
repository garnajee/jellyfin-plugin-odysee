using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Security;

namespace Jellyfin.Plugin.Odysee.Images;

/// <summary>Resolves a host name to addresses (injectable for tests).</summary>
/// <param name="host">Host name.</param>
/// <param name="cancellationToken">Cancellation.</param>
/// <returns>The resolved addresses.</returns>
internal delegate Task<IPAddress[]> HostResolver(string host, CancellationToken cancellationToken);

/// <summary>Opens a TCP connection to an already validated address (injectable for tests).</summary>
/// <param name="address">Validated address.</param>
/// <param name="port">Port.</param>
/// <param name="cancellationToken">Cancellation.</param>
/// <returns>The connected stream.</returns>
internal delegate Task<Stream> TcpConnector(IPAddress address, int port, CancellationToken cancellationToken);

/// <summary>Refusal by the address or port policy (never a URL or full address in the message).</summary>
public sealed class SsrfRefusedException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfRefusedException"/> class.
    /// </summary>
    public SsrfRefusedException()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfRefusedException"/> class.
    /// </summary>
    /// <param name="message">Reason for the refusal.</param>
    public SsrfRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfRefusedException"/> class.
    /// </summary>
    /// <param name="message">Reason for the refusal.</param>
    /// <param name="innerException">Cause.</param>
    public SsrfRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Logic of the <c>SocketsHttpHandler.ConnectCallback</c> (ADR-005 §2): ONE DNS resolution, validation of EACH
/// address by <see cref="IpAddressPolicy"/>, then connection to a validated address, without a second resolution (hence
/// no possible DNS rebinding between the check and the connection).
/// </summary>
internal static class SafeConnector
{
    public const int AllowedPort = 443;

    public static HostResolver SystemResolver { get; } = (host, ct) => Dns.GetHostAddressesAsync(host, ct);

    public static TcpConnector SystemConnector { get; } = async (address, port, ct) =>
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    };

    public static async Task<Stream> ConnectAsync(string host, int port, HostResolver resolver, TcpConnector connector, CancellationToken cancellationToken)
    {
        if (port != AllowedPort)
        {
            throw new SsrfRefusedException("port not allowed");
        }

        // A literal IP is never accepted as a host (ADR-005 §2).
        if (IPAddress.TryParse(host, out _))
        {
            throw new SsrfRefusedException("ip literal host");
        }

        var addresses = await resolver(host, cancellationToken).ConfigureAwait(false);
        if (addresses is null || addresses.Length == 0)
        {
            throw new SsrfRefusedException("host did not resolve");
        }

        // The whole set is refused if ONE address is: a host mixing public and private is suspect.
        foreach (var address in addresses)
        {
            if (!IpAddressPolicy.IsAllowed(address))
            {
                throw new SsrfRefusedException("address not allowed");
            }
        }

        List<Exception>? failures = null;
        foreach (var address in addresses)
        {
            try
            {
                return await connector(address, port, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                (failures ??= []).Add(ex);
            }
        }

        throw new AggregateException("connection failed", failures!);
    }
}
