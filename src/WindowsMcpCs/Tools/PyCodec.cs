using System.Runtime.InteropServices;
using System.Text;

namespace WindowsMcpCs.Tools;

internal static class ByteArrayExtensions
{
    public static bool StartsWith(this byte[] array, byte[] prefix) =>
        array.Length >= prefix.Length &&
        array.AsSpan(0, prefix.Length).SequenceEqual(prefix);
}

/// <summary>
/// Python codec names for FileSystem read/write: BOM handling on read and
/// append, strict encoding on write (errors='replace' only when reading),
/// and Windows code pages for the legacy codecs .NET does not bundle.
/// </summary>
internal sealed class PyCodec
{
    public static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    public static readonly byte[] Utf16LeBom = [0xFF, 0xFE];
    public static readonly byte[] Utf16BeBom = [0xFE, 0xFF];

    public required string LookupName { get; init; }
    public byte[] Preamble { get; init; } = [];
    private Encoding? Enc { get; init; }
    private Encoding? EncBe { get; init; }
    private BomKind Bom { get; init; }
    private bool Ascii { get; init; }
    private int CodePage { get; init; }
    private char[]? DecodeTable { get; init; }
    private Dictionary<char, byte>? EncodeTable { get; init; }

    private enum BomKind { None, Utf8Sig, Utf16, Utf32 }

    private static Encoding Strict(string name) => Encoding.GetEncoding(name,
        EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);

    public static PyCodec Lookup(string name)
    {
        var key = name.Trim().ToLowerInvariant()
            .Replace('-', '_').Replace(' ', '_');
        switch (key)
        {
            case "utf_8" or "utf8" or "u8" or "utf" or "cp65001":
                return new PyCodec { LookupName = "utf-8", Enc = Strict("UTF-8") };
            case "utf_8_sig" or "utf8_sig":
                return new PyCodec
                {
                    LookupName = "utf-8-sig", Enc = Strict("UTF-8"),
                    Preamble = Utf8Bom, Bom = BomKind.Utf8Sig,
                };
            case "utf_16" or "utf16" or "u16":
                return new PyCodec
                {
                    LookupName = "utf-16", Enc = Strict("UTF-16LE"),
                    EncBe = Strict("UTF-16BE"), Preamble = Utf16LeBom,
                    Bom = BomKind.Utf16,
                };
            case "utf_16_le" or "utf16_le":
                return new PyCodec
                    { LookupName = "utf-16-le", Enc = Strict("UTF-16LE") };
            case "utf_16_be" or "utf16_be":
                return new PyCodec
                    { LookupName = "utf-16-be", Enc = Strict("UTF-16BE") };
            case "utf_32" or "utf32" or "u32":
                return new PyCodec
                {
                    LookupName = "utf-32", Enc = Strict("UTF-32LE"),
                    EncBe = Strict("UTF-32BE"),
                    Preamble = [0xFF, 0xFE, 0, 0], Bom = BomKind.Utf32,
                };
            case "utf_32_le" or "utf32_le":
                return new PyCodec
                    { LookupName = "utf-32-le", Enc = Strict("UTF-32LE") };
            case "utf_32_be" or "utf32_be":
                return new PyCodec
                    { LookupName = "utf-32-be", Enc = Strict("UTF-32BE") };
            case "ascii" or "us_ascii" or "iso646_us":
                return new PyCodec
                    { LookupName = "ascii", Enc = Strict("US-ASCII"), Ascii = true };
            case "iso8859_1" or "iso_8859_1" or "latin1" or "latin_1" or "l1"
                or "iso8859" or "cp819":
                return new PyCodec
                {
                    LookupName = "iso8859-1", Enc = Strict("ISO-8859-1"),
                };
            case "mbcs":
                return CodePageCodec("mbcs", GetACP());
        }
        if (CodePages.TryGetValue(key, out var cp))
            return CodePageCodec(CanonicalName(key), cp);
        throw new ArgumentException($"unknown encoding: {name}");
    }

    private static string CanonicalName(string key) => key switch
    {
        "windows_1252" => "cp1252",
        "sjis" or "ms932" => "cp932",
        "uhc" => "cp949",
        _ => key,
    };

    private static readonly Dictionary<string, int> CodePages = new()
    {
        ["cp037"] = 37, ["cp437"] = 437, ["cp737"] = 737, ["cp775"] = 775,
        ["cp850"] = 850, ["cp852"] = 852, ["cp855"] = 855, ["cp857"] = 857,
        ["cp858"] = 858, ["cp860"] = 860, ["cp861"] = 861, ["cp862"] = 862,
        ["cp863"] = 863, ["cp864"] = 864, ["cp865"] = 865, ["cp866"] = 866,
        ["cp869"] = 869, ["cp874"] = 874,
        ["cp932"] = 932, ["shift_jis"] = 932, ["sjis"] = 932, ["ms932"] = 932,
        ["cp936"] = 936, ["gbk"] = 936, ["gb2312"] = 936,
        ["cp949"] = 949, ["euc_kr"] = 949, ["uhc"] = 949,
        ["cp950"] = 950, ["big5"] = 950, ["big5hkscs"] = 950,
        ["cp1250"] = 1250, ["windows_1250"] = 1250,
        ["cp1251"] = 1251, ["windows_1251"] = 1251,
        ["cp1252"] = 1252, ["windows_1252"] = 1252,
        ["cp1253"] = 1253, ["windows_1253"] = 1253,
        ["cp1254"] = 1254, ["windows_1254"] = 1254,
        ["cp1255"] = 1255, ["windows_1255"] = 1255,
        ["cp1256"] = 1256, ["windows_1256"] = 1256,
        ["cp1257"] = 1257, ["windows_1257"] = 1257,
        ["cp1258"] = 1258, ["windows_1258"] = 1258,
        ["iso8859_2"] = 28592, ["iso8859_3"] = 28593,
        ["iso8859_4"] = 28594, ["iso8859_5"] = 28595,
        ["iso8859_6"] = 28596, ["iso8859_7"] = 28597,
        ["iso8859_8"] = 28598, ["iso8859_9"] = 28599,
        ["iso8859_10"] = 28600, ["iso8859_13"] = 28603,
        ["iso8859_14"] = 28604, ["iso8859_15"] = 28605,
        ["iso8859_16"] = 28606,
        ["koi8_r"] = 20866, ["koi8_u"] = 21866, ["mac_roman"] = 10000,
    };

    private static PyCodec CodePageCodec(string lookupName, int codePage)
    {
        // Single-byte pages get a table; DBCS pages convert whole buffers.
        var singleByte = codePage is not (932 or 936 or 949 or 950);
        char[]? decodeTable = null;
        Dictionary<char, byte>? encodeTable = null;
        if (singleByte)
        {
            decodeTable = new char[256];
            encodeTable = new Dictionary<char, byte>();
            for (var b = 0; b < 256; b++)
            {
                var ch = DecodeCodePage(codePage, [(byte)b]);
                decodeTable[b] = ch.Length == 1 ? ch[0] : '\uFFFD';
                if (decodeTable[b] != '\uFFFD')
                    encodeTable.TryAdd(decodeTable[b], (byte)b);
            }
        }
        return new PyCodec
        {
            LookupName = lookupName, CodePage = codePage,
            DecodeTable = decodeTable, EncodeTable = encodeTable,
        };
    }

    [DllImport("kernel32.dll")]
    private static extern int GetACP();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MultiByteToWideChar(int codePage, uint flags,
        byte[] multiByte, int multiByteCount, char[]? wideChar, int wideCount);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WideCharToMultiByte(int codePage, uint flags,
        char[] wideChar, int wideCount, byte[]? multiByte, int multiByteCount,
        IntPtr defaultChar, out bool usedDefaultChar);

    private static string DecodeCodePage(int codePage, byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        var count = MultiByteToWideChar(codePage, 0, bytes, bytes.Length,
            null, 0);
        if (count <= 0) return new string('\uFFFD', bytes.Length);
        var chars = new char[count];
        var written = MultiByteToWideChar(codePage, 0, bytes, bytes.Length,
            chars, count);
        return written > 0 ? new string(chars, 0, written) : "";
    }

    private byte[] EncodeCodePage(string text)
    {
        if (EncodeTable != null)
        {
            var bytes = new byte[text.Length];
            for (var i = 0; i < text.Length; i++)
            {
                if (!EncodeTable.TryGetValue(text[i], out var b))
                    throw EncodeError(text[i], i);
                bytes[i] = b;
            }
            return bytes;
        }
        var chars = text.ToCharArray();
        const uint wcNoBestFit = 0x400;
        var count = WideCharToMultiByte(CodePage, wcNoBestFit, chars,
            chars.Length, null, 0, IntPtr.Zero, out var usedDefault);
        if (count <= 0 || usedDefault)
        {
            // Find the first unencodable character for the message.
            for (var i = 0; i < text.Length; i++)
            {
                WideCharToMultiByte(CodePage, wcNoBestFit, [text[i]], 1,
                    null, 0, IntPtr.Zero, out var bad);
                if (bad) throw EncodeError(text[i], i);
            }
            throw EncodeError(text.Length > 0 ? text[0] : '?', 0);
        }
        var result = new byte[count];
        WideCharToMultiByte(CodePage, wcNoBestFit, chars, chars.Length,
            result, count, IntPtr.Zero, out _);
        return result;
    }

    private ArgumentException EncodeError(char c, int position) =>
        new($"'{LookupName}' codec can't encode character " +
            $"'\\u{(int)c:x4}' in position {position}: " +
            "character maps to <undefined>");

    private (int Skip, Encoding? Encoding) BomPlan(byte[] head)
    {
        switch (Bom)
        {
            case BomKind.Utf8Sig:
                return (head.StartsWith(Utf8Bom) ? 3 : 0, Enc);
            case BomKind.Utf16:
                if (head.StartsWith(Utf16LeBom)) return (2, Enc);
                if (head.StartsWith(Utf16BeBom)) return (2, EncBe);
                return (0, Enc);
            case BomKind.Utf32:
                if (head.StartsWith([0xFF, 0xFE, 0, 0])) return (4, Enc);
                if (head.StartsWith([0, 0, 0xFE, 0xFF])) return (4, EncBe);
                return (0, Enc);
            default:
                return (0, Enc);
        }
    }

    public string Decode(byte[] bytes)
    {
        var (skip, encoding) = BomPlan(bytes);
        if (skip > 0) bytes = bytes[skip..];
        if (Ascii)
            return new string(bytes.Select(
                b => b < 128 ? (char)b : '\uFFFD').ToArray());
        if (CodePage != 0)
            return DecodeTable != null
                ? new string(bytes.Select(b => DecodeTable[b]).ToArray())
                : DecodeCodePage(CodePage, bytes);
        return encoding!.GetString(bytes);
    }

    public IEnumerable<string> DecodeStream(Stream stream)
    {
        var head = new byte[4];
        var headRead = 0;
        while (headRead < 4)
        {
            var n = stream.Read(head, headRead, 4 - headRead);
            if (n == 0) break;
            headRead += n;
        }
        var (skip, encoding) = BomPlan(head[..headRead]);
        var first = head[skip..headRead];

        if (Ascii || DecodeTable != null)
        {
            if (first.Length > 0) yield return Decode(first);
            var buf = new byte[65536];
            int read;
            while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                yield return Decode(buf[..read]);
            yield break;
        }
        if (CodePage != 0)
        {
            // DBCS: chunk boundaries could split a character; decode whole.
            using var ms = new MemoryStream();
            ms.Write(first, 0, first.Length);
            stream.CopyTo(ms);
            yield return DecodeCodePage(CodePage, ms.ToArray());
            yield break;
        }
        var decoder = encoding!.GetDecoder();
        var byteBuf = new byte[65536];
        var charBuf = new char[65540];
        var pending = first;
        while (true)
        {
            var bytes = pending;
            pending = [];
            if (bytes.Length == 0)
            {
                var read = stream.Read(byteBuf, 0, byteBuf.Length);
                if (read == 0)
                {
                    var tail = decoder.GetChars([], 0, 0, charBuf, 0, true);
                    if (tail > 0) yield return new string(charBuf, 0, tail);
                    yield break;
                }
                bytes = byteBuf[..read];
            }
            var count = decoder.GetChars(bytes, 0, bytes.Length,
                charBuf, 0, flush: false);
            if (count > 0) yield return new string(charBuf, 0, count);
        }
    }

    public byte[] Encode(string text)
    {
        if (CodePage != 0) return EncodeCodePage(text);
        try
        {
            return Enc!.GetBytes(text);
        }
        catch (EncoderFallbackException e)
        {
            throw EncodeError(e.CharUnknown, Math.Max(0, e.Index));
        }
    }
}
