using System.Globalization;
using System.Text;

namespace BuildingBlocks.Messaging;

public static class RabbitMqHeaders
{
    public const string CorrelationId = "x-correlation-id";
    public const string RetryCount = "x-retry-count";

    /// <summary>
    /// Reads the integer retry counter from RabbitMQ message headers, returning 0 when missing or invalid.
    /// </summary>
    public static int GetRetryCount(IDictionary<string, object?>? headers)
    {
        if (headers is null || !headers.TryGetValue(RetryCount, out var raw) || raw is null)
        {
            return 0;
        }

        return raw switch
        {
            int i => Math.Max(0, i),
            long l => (int)Math.Clamp(l, 0, int.MaxValue),
            short s => Math.Max(0, (int)s),
            byte b => b,
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => Math.Max(0, parsed),
            string str when int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => Math.Max(0, parsed),
            _ => 0
        };
    }
}
