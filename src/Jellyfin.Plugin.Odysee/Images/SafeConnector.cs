using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Security;

namespace Jellyfin.Plugin.Odysee.Images;

/// <summary>Résout un nom d'hôte en adresses (injectable pour les tests).</summary>
/// <param name="host">Nom d'hôte.</param>
/// <param name="cancellationToken">Annulation.</param>
/// <returns>Les adresses résolues.</returns>
internal delegate Task<IPAddress[]> HostResolver(string host, CancellationToken cancellationToken);

/// <summary>Ouvre une connexion TCP vers une adresse déjà validée (injectable pour les tests).</summary>
/// <param name="address">Adresse validée.</param>
/// <param name="port">Port.</param>
/// <param name="cancellationToken">Annulation.</param>
/// <returns>Le flux connecté.</returns>
internal delegate Task<Stream> TcpConnector(IPAddress address, int port, CancellationToken cancellationToken);

/// <summary>Refus de la politique d'adresses ou de port (jamais d'URL ni d'adresse complète dans le message).</summary>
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
    /// <param name="message">Raison du refus.</param>
    public SsrfRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfRefusedException"/> class.
    /// </summary>
    /// <param name="message">Raison du refus.</param>
    /// <param name="innerException">Cause.</param>
    public SsrfRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Logique du <c>SocketsHttpHandler.ConnectCallback</c> (ADR-005 §2) : UNE résolution DNS, validation de CHAQUE
/// adresse par <see cref="IpAddressPolicy"/>, puis connexion à une adresse validée, sans seconde résolution (donc
/// aucune reliaison DNS possible entre le contrôle et la connexion).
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

        // Une IP littérale n'est jamais acceptée comme hôte (ADR-005 §2).
        if (IPAddress.TryParse(host, out _))
        {
            throw new SsrfRefusedException("ip literal host");
        }

        var addresses = await resolver(host, cancellationToken).ConfigureAwait(false);
        if (addresses is null || addresses.Length == 0)
        {
            throw new SsrfRefusedException("host did not resolve");
        }

        // Tout l'ensemble est refusé si UNE adresse l'est : un hôte qui mêle public et privé est suspect.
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
