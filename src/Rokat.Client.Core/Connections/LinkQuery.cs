namespace Rokat.Client.Core.Connections;

/// <summary>Decodes the unique, explicitly allowed query parameters of a Rokat link.</summary>
internal static class LinkQuery
{
    internal static Dictionary<string, string> Parse(string query, IReadOnlySet<string> allowed,
        Func<FormatException> invalidParameter, Func<FormatException> invalidEncoding, bool rejectControlCharacters)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (query.Length == 0) return values;

        foreach (var part in query.Split('&'))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0 || separator == part.Length - 1) throw invalidParameter();
            var key = Decode(part[..separator]);
            var value = Decode(part[(separator + 1)..]);
            if (!allowed.Contains(key) || !values.TryAdd(key, value)) throw invalidParameter();
        }

        return values;

        string Decode(string component)
        {
            for (var index = component.IndexOf('%'); index >= 0; index = component.IndexOf('%', index + 3))
                if (index + 2 >= component.Length || !Uri.IsHexDigit(component[index + 1]) ||
                    !Uri.IsHexDigit(component[index + 2]))
                    throw invalidEncoding();

            string decoded;
            try
            {
                // Decode percent runs with strict UTF-8 so malformed byte sequences cannot survive parsing.
                var result = new System.Text.StringBuilder();
                var utf8 = new System.Text.UTF8Encoding(false, true);
                for (var index = 0; index < component.Length;)
                {
                    if (component[index] != '%')
                    {
                        result.Append(component[index++]);
                        continue;
                    }
                    var bytes = new List<byte>();
                    while (index < component.Length && component[index] == '%')
                    {
                        bytes.Add(Convert.ToByte(component.Substring(index + 1, 2), 16));
                        index += 3;
                    }
                    result.Append(utf8.GetString(bytes.ToArray()));
                }
                decoded = result.ToString();
            }
            catch (System.Text.DecoderFallbackException) { throw invalidEncoding(); }
            if (rejectControlCharacters && decoded.Any(char.IsControl)) throw invalidParameter();
            return decoded;
        }
    }
}
