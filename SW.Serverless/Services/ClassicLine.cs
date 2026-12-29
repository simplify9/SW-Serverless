using System;
using Newtonsoft.Json;
using SW.Serverless.Sdk;

namespace SW.Serverless
{
    /// <summary>
    /// What a call's argument is written as on the classic protocol's one line per command:
    /// <c>#!#command#!#argument#!#</c>, ended by a line break.
    /// </summary>
    /// <remarks>
    /// The adapter reads a line up to the first carriage return or line feed and splits it on the
    /// delimiter. A line feed is written as <see cref="Constants.NewLineIdentifier"/>, but a carriage
    /// return ended the line early and what followed it was read as the next command, and a
    /// delimiter inside the argument made the line unreadable. So neither goes out as it is: text
    /// that holds one is refused, since the adapter has no way to be told it apart, and in JSON the
    /// delimiter is written with an escape the adapter's JSON reader turns back.
    /// </remarks>
    internal static class ClassicLine
    {
        /// <summary>Whether <paramref name="text"/> would end the line or split it.</summary>
        public static bool Breaks(string text) =>
            text.Contains('\r') || text.Contains(Constants.Delimiter, StringComparison.Ordinal);

        /// <summary>The result in an answer line, <c>#!#result#!#</c>; false when the line is not one.</summary>
        public static bool TryReadAnswer(string line, out string result)
        {
            var d = Constants.Delimiter;
            if (line.Length >= 2 * d.Length && line.StartsWith(d, StringComparison.Ordinal) && line.EndsWith(d, StringComparison.Ordinal))
            {
                result = line[d.Length..^d.Length];
                return true;
            }

            result = null;
            return false;
        }

        public static string Argument(object input)
        {
            if (input == null) return Constants.NullIdentifier;

            if (input is string || input.GetType().IsPrimitive)
            {
                var text = input.ToString();
                if (Breaks(text))
                    throw new ArgumentException(
                        $"A text argument can't hold a carriage return or '{Constants.Delimiter}': the adapter " +
                        "reads one command per line and would take what follows as another command.", nameof(input));
                return text;
            }

            // A serializer writes a carriage return inside a string as \r, so one left as the
            // character is only layout between values and can go. The delimiter can only be inside
            // a string, where \u0023 is another way to write '#'.
            return JsonConvert.SerializeObject(input)
                .Replace(Constants.Delimiter, "#!\\u0023", StringComparison.Ordinal)
                .Replace("\r", "");
        }
    }
}
