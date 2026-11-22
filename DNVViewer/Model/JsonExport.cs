using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AdvancedDNV;

namespace DNVViewer.Model;

/// <summary> Drzewo DNV jako JSON: kontenery → obiekty, wartości w swoim typie (bajty jako Base64, daty ISO 8601) </summary>
internal static class JsonExport
{
    public static string ToJson(Container root)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            Write(w, root);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void Write(Utf8JsonWriter w, Container c)
    {
        KeyValuePair<string, Value>[] values;
        KeyValuePair<string, Container>[] subs;
        lock (c.SyncRoot)
        {
            values = c.ValuesList.ToArray();
            subs = c.ContainerList.ToArray();
        }
        w.WriteStartObject();
        foreach (var (name, v) in values.OrderBy(x => x.Key, NaturalComparer.Instance))
        {
            if (!v.TryGetContent(out var code, out var b))
                continue;
            w.WritePropertyName(name);
            WriteValue(w, code, b);
        }
        foreach (var (name, sub) in subs.OrderBy(x => x.Key, NaturalComparer.Instance))
        {
            w.WritePropertyName(name);
            Write(w, sub);
        }
        w.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter w, DNVType code, ReadOnlySpan<byte> b)
    {
        switch (code)
        {
            case DNVType.Bool: w.WriteBooleanValue(b[0] != 0); break;
            case DNVType.Byte: w.WriteNumberValue(b[0]); break;
            case DNVType.Short: w.WriteNumberValue(MemoryMarshal.Read<short>(b)); break;
            case DNVType.UShort: w.WriteNumberValue(MemoryMarshal.Read<ushort>(b)); break;
            case DNVType.Int: w.WriteNumberValue(MemoryMarshal.Read<int>(b)); break;
            case DNVType.UInt: w.WriteNumberValue(MemoryMarshal.Read<uint>(b)); break;
            case DNVType.Long: w.WriteNumberValue(MemoryMarshal.Read<long>(b)); break;
            case DNVType.ULong: w.WriteNumberValue(MemoryMarshal.Read<ulong>(b)); break;
            case DNVType.Float: w.WriteNumberValue(MemoryMarshal.Read<float>(b)); break;
            case DNVType.Double: w.WriteNumberValue(MemoryMarshal.Read<double>(b)); break;
            case DNVType.Decimal: w.WriteNumberValue((decimal)ValueCodec.Decode(code, b)); break;
            case DNVType.String: w.WriteStringValue(Encoding.UTF8.GetString(b)); break;
            case DNVType.DateTime: w.WriteStringValue(new DateTime(MemoryMarshal.Read<long>(b)).ToString("o", CultureInfo.InvariantCulture)); break;
            case DNVType.TimeSpan: w.WriteStringValue(new TimeSpan(MemoryMarshal.Read<long>(b)).ToString("c", CultureInfo.InvariantCulture)); break;
            case DNVType.Guid: w.WriteStringValue(new Guid(b[..16]).ToString("D")); break;
            case DNVType.ByteArray: w.WriteBase64StringValue(b); break;
            case DNVType.IntArray:
                w.WriteStartArray();
                foreach (int x in MemoryMarshal.Cast<byte, int>(b)) w.WriteNumberValue(x);
                w.WriteEndArray();
                break;
            case DNVType.LongArray:
                w.WriteStartArray();
                foreach (long x in MemoryMarshal.Cast<byte, long>(b)) w.WriteNumberValue(x);
                w.WriteEndArray();
                break;
            case DNVType.DoubleArray:
                w.WriteStartArray();
                foreach (double x in MemoryMarshal.Cast<byte, double>(b)) w.WriteNumberValue(x);
                w.WriteEndArray();
                break;
            case DNVType.StringArray:
                w.WriteStartArray();
                foreach (string s in (string[])ValueCodec.Decode(code, b)) w.WriteStringValue(s);
                w.WriteEndArray();
                break;
            default: w.WriteNullValue(); break;
        }
    }
}
