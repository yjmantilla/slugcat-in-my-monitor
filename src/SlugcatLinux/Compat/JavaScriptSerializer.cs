using System;
using System.Collections.Generic;
using System.Text.Json;

namespace System.Web.Script.Serialization
{
    /// <summary>
    /// Stand-in for .NET Framework's JavaScriptSerializer (System.Web.Extensions), which does not
    /// exist on .NET 10. Same return shapes: objects -> Dictionary&lt;string, object&gt;, arrays ->
    /// object[], integers -> int (or long), other numbers -> decimal, plus bool/string/null.
    /// Typed (de)serialization keeps .NET property names, like the original.
    /// </summary>
    public sealed class JavaScriptSerializer
    {
        private static readonly JsonSerializerOptions TypedOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
            PropertyNamingPolicy = null,
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        private static readonly JsonDocumentOptions DocumentOptions = new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };

        public int MaxJsonLength { get; set; } = int.MaxValue;
        public int RecursionLimit { get; set; } = 100;

        public T Deserialize<T>(string input)
        {
            return JsonSerializer.Deserialize<T>(input, TypedOptions);
        }

        public string Serialize(object obj)
        {
            return JsonSerializer.Serialize(obj, obj == null ? typeof(object) : obj.GetType(), TypedOptions);
        }

        public object DeserializeObject(string input)
        {
            using (JsonDocument doc = JsonDocument.Parse(input, DocumentOptions))
                return Convert(doc.RootElement);
        }

        private static object Convert(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (JsonProperty property in element.EnumerateObject()) map[property.Name] = Convert(property.Value);
                    return map;
                case JsonValueKind.Array:
                    List<object> list = new List<object>(element.GetArrayLength());
                    foreach (JsonElement item in element.EnumerateArray()) list.Add(Convert(item));
                    return list.ToArray();
                case JsonValueKind.String: return element.GetString();
                case JsonValueKind.Number:
                    if (element.TryGetInt32(out int i)) return i;
                    if (element.TryGetInt64(out long l)) return l;
                    return element.GetDecimal();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                default: return null;
            }
        }
    }
}
