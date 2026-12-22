using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Acre.Certificates;
using Acre.Localization;
using Novell.Directory.Ldap;

namespace Acre.Directory;

/// <summary>Opens LDAP connections. They always use TLS, from the start or with StartTLS before anything is sent.</summary>
internal static class LdapChannel
{
    public const int OperationTimeoutMs = 10_000;
    private const int MaxAddresses = 4;

    /// <param name="failure">What to report for an LDAP result code.</param>
    /// <param name="tlsFailed">What to report when the connection broke without one.</param>
    public static async Task<LdapConnection> OpenAsync(TrustStore trust, string host, int port, bool startTls, string name, string password,
        Func<int, DirectoryFailure> failure, string tlsFailed, CancellationToken ct)
    {
        // A server takes a name without a password for an anonymous visitor and accepts it.
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(password))
            throw failure(LdapException.InvalidCredentials);
        IPAddress?[] addresses;
        try { addresses = IPAddress.TryParse(host, out _) ? new IPAddress?[] { null } : (await Dns.GetHostAddressesAsync(host, ct)).Take(MaxAddresses).ToArray(); }
        catch (SocketException) { throw failure(LdapException.ConnectError); }
        // The library knows only the first address, but a domain name stands for all its domain controllers.
        for (var i = 0; i < addresses.Length - 1; i++)
            try { return await OpenAsync(addresses[i]); }
            catch (Unreachable) { }
        try { return await OpenAsync(addresses.LastOrDefault()); }
        catch (Unreachable) { throw failure(LdapException.ConnectError); }

        async Task<LdapConnection> OpenAsync(IPAddress? address)
        {
            var options = new LdapConnectionOptions().ConfigureSslProtocols(SslProtocols.Tls12 | SslProtocols.Tls13);
            if (address is not null) options.ConfigureIpAddressFilter(address.Equals);
            if (!startTls) options.UseSsl();
            Msg? certificateProblem = null;
            options.ConfigureRemoteCertificateValidationCallback((_, certificate, chain, errors) =>
            {
                if (trust.Accepts(certificate, chain, errors))
                    return true;
                certificateProblem = TrustStore.Problem(host, certificate, errors);
                return false;
            });
            var connection = new LdapConnection(options) { ConnectionTimeout = OperationTimeoutMs };
            connection.Constraints = new LdapConstraints { TimeLimit = OperationTimeoutMs, ReferralFollowing = false };
            var connected = false;
            try
            {
                await connection.ConnectAsync(host, port, ct);
                connected = true;
                if (startTls) await connection.StartTlsAsync(ct);
                await connection.BindAsync(LdapConnection.LdapV3, name, password, ct);
                return connection;
            }
            catch (Exception e)
            {
                connection.Dispose();
                ct.ThrowIfCancellationRequested();
                if (certificateProblem is not null) throw new DirectoryFailure(certificateProblem);
                if (!connected && e is LdapException { ResultCode: LdapException.ConnectError or LdapException.LdapTimeout }) throw new Unreachable();
                if (e is LdapException ldap) throw failure(ldap.ResultCode);
                if (e is SocketException or IOException or AuthenticationException or TimeoutException or OperationCanceledException)
                    throw new DirectoryFailure(tlsFailed);
                throw;
            }
        }
    }

    private sealed class Unreachable : Exception;
}
