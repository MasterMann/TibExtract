using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace TibExtract.Format;

/// <summary>The XML attributes of a <see cref="RecordType.Config"/> record.</summary>
public sealed partial class SliceConfig
{
    private SliceConfig(Dictionary<string, string> attributes) => Attributes = attributes;

    /// <summary>Attribute name to XML text, for example `metainfo`, `product_info` and `task_id`.</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; }

    /// <summary>Value of <c>&lt;encryption value="..."/&gt;</c> in `metainfo`; `none` for an unprotected backup. Null when absent.</summary>
    public string? Encryption => MetaInfoValue(EncryptionRegex());

    /// <summary>Value of <c>&lt;compression value="..."/&gt;</c> in `metainfo`, for example `normal`. Null when absent.</summary>
    public string? Compression => MetaInfoValue(CompressionRegex());

    /// <summary>Product name, version and build from `metainfo`, for example `Acronis True Image 23.2 build 13660`. Null when absent.</summary>
    public string? Product
    {
        get
        {
            if (!Attributes.TryGetValue("metainfo", out string? xml))
                return null;

            Match name = ProductRegex().Match(xml);
            Match version = VersionRegex().Match(xml);
            Match build = BuildRegex().Match(xml);

            return name.Success && version.Success && build.Success
                ? $"{name.Groups[1].Value} {version.Groups[1].Value}.{version.Groups[2].Value} build {build.Groups[1].Value}"
                : null;
        }
    }

    /// <summary>Parses the payload of a config record.</summary>
    /// <remarks>
    /// Layout: a 165-byte binary prefix, a UInt32 attribute count, then per attribute a UInt32 character count and
    /// UTF-16LE name followed by a UInt32 character count and UTF-16LE value that starts with a byte order mark.
    /// </remarks>
    /// <exception cref="InvalidDataException">An attribute runs past the end of the payload.</exception>
    public static SliceConfig Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < TibConstants.ConfigPrefixLength + 4)
            throw new InvalidDataException("Config record is too short.");

        int pos = TibConstants.ConfigPrefixLength;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(payload[pos..]);
        pos += 4;

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);

        for (uint i = 0; i < count; i++)
        {
            string key = ReadString(payload, ref pos);
            string value = ReadString(payload, ref pos);
            attributes[key] = value.TrimStart('\uFEFF');
        }

        return new SliceConfig(attributes);
    }

    private static string ReadString(ReadOnlySpan<byte> payload, ref int pos)
    {
        if (payload.Length - pos < 4)
            throw new InvalidDataException("Config record is truncated.");

        uint chars = BinaryPrimitives.ReadUInt32LittleEndian(payload[pos..]);
        pos += 4;

        if (chars > (uint)(payload.Length - pos) / 2)
            throw new InvalidDataException("Config record is truncated.");

        string text = Encoding.Unicode.GetString(payload.Slice(pos, (int)chars * 2));
        pos += (int)chars * 2;
        return text;
    }

    private string? MetaInfoValue(Regex regex)
    {
        if (!Attributes.TryGetValue("metainfo", out string? xml))
            return null;

        Match match = regex.Match(xml);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex("<encryption\\s+value=\"([^\"]*)\"")]
    private static partial Regex EncryptionRegex();

    [GeneratedRegex("<compression\\s+value=\"([^\"]*)\"")]
    private static partial Regex CompressionRegex();

    [GeneratedRegex("<productinfo\\s+name=\"([^\"]*)\"")]
    private static partial Regex ProductRegex();

    [GeneratedRegex("<version\\s+major=\"(\\d+)\"\\s+minor=\"(\\d+)\"")]
    private static partial Regex VersionRegex();

    [GeneratedRegex("<build\\s+number=\"(\\d+)\"")]
    private static partial Regex BuildRegex();
}
