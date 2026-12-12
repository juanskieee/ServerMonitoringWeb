using System.Security.Cryptography;
using System.Text;

namespace ServerMonitoringWeb.Models;

// Sign the exact UTF-8 JSON and route identity, never transmit the shared secret.
internal static class AgentSignature
{
    internal static string Sign(string secret, string serverId, byte[] payload)
    {
        var prefix = Encoding.UTF8.GetBytes("ServerMonitoringAgent:v1:" + serverId.ToLowerInvariant() + "\n");
        var message = new byte[prefix.Length + payload.Length];
        prefix.CopyTo(message, 0);
        payload.CopyTo(message, prefix.Length);
        return Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(secret), message));
    }

    internal static bool Verify(string secret, string serverId, byte[] payload, string signature)
    {
        if (signature.Length != 64 || !signature.All(Uri.IsHexDigit))
            return false;
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(Sign(secret, serverId, payload)),
            Convert.FromHexString(signature));
    }
}
