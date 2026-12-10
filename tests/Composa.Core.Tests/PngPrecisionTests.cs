using System.Buffers.Binary;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class PngPrecisionTests
{
    [Fact]
    public void Embedded_Adobe_RGB_is_converted_in_float_against_an_independent_LittleCMS_reference()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Precision");
        using var input = File.OpenRead(Path.Combine(root, "png16-adobe-rgb.png"));
        using var referenceInput = File.OpenRead(Path.Combine(root, "png16-srgb-reference.png"));
        using var actual = Png16Codec.TryDecode(input)!;
        using var reference = Png16Codec.TryDecode(referenceInput)!;
        var colors = new PixelBuffer(actual); var expected = new PixelBuffer(reference);
        for (var y = 0; y < actual.Height; y++)
        for (var x = 0; x < actual.Width; x++)
        {
            var a = colors.Read(x, y); var b = expected.Read(x, y);
            Assert.InRange(Math.Abs(a.R - b.R), 0, .005);
            Assert.InRange(Math.Abs(a.G - b.G), 0, .005);
            Assert.InRange(Math.Abs(a.B - b.B), 0, .005);
        }
        // Conversion is not a profile assignment: red changes materially from the source's encoded value.
        Assert.True(Math.Abs(colors.Read(0, 0).R - 33000 / 65535f) > .05);
        Assert.True(Enumerable.Range(0, 17).Select(x => colors.Read(x, 0).R).Distinct().Count() == 17);
    }

    private static string Fixture(int type, bool interlaced) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Precision", $"png16-{type}-{(interlaced ? "adam7" : "plain")}.png");

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(6, false)]
    [InlineData(6, true)]
    public void Independent_16_bit_PNG_fixtures_keep_the_low_bits_in_all_color_types_and_Adam7(int type, bool interlaced)
    {
        var bytes = File.ReadAllBytes(Fixture(type, interlaced));
        Assert.Equal(16, bytes[24]); Assert.Equal(type, bytes[25]); Assert.Equal(interlaced ? 1 : 0, bytes[28]);
        using var stream = new MemoryStream(bytes);
        using var decoded = Png16Codec.TryDecode(stream)!;
        Assert.NotNull(decoded);
        Assert.Equal(SKColorType.RgbaF32, decoded.ColorType);
        var pixels = new PixelBuffer(decoded);
        for (var y = 0; y < 9; y++)
        for (var x = 0; x < 17; x++)
        {
            var expectedR = (24000 + x * 19 + y * 13) / 65535f;
            var expectedG = type is 0 or 4 ? expectedR : (24000 + x * 19 + y * 13 + 401) / 65535f;
            var expectedB = type is 0 or 4 ? expectedR : (24000 + x * 19 + y * 13 + 802) / 65535f;
            var expectedA = type is 4 or 6 ? (10000 + (x * 173 + y * 531) % 50000) / 65535f : 1;
            var actual = pixels.Read(x, y).Straight;
            Assert.InRange(Math.Abs(actual.R - expectedR), 0, 0.000002);
            Assert.InRange(Math.Abs(actual.G - expectedG), 0, 0.000002);
            Assert.InRange(Math.Abs(actual.B - expectedB), 0, 0.000002);
            Assert.InRange(Math.Abs(actual.A - expectedA), 0, 0.000002);
        }
    }

    [Fact]
    public void Float_working_pixels_and_PNG16_round_trip_keep_512_adjacent_levels()
    {
        using var source = Pixels.NewColor(512, 1, ColorDepth.Sixteen);
        var pixels = new PixelBuffer(source);
        for (var x = 0; x < 512; x++)
        {
            var value = (24000 + x) / 65535f;
            pixels.Write(x, 0, new(value, value, value, 1));
        }
        using var copy = Pixels.NewLike(source);
        using (var canvas = new SKCanvas(copy)) canvas.DrawBitmap(source, 0, 0);
        Assert.Equal(source.Bytes, copy.Bytes);
        var encoded = ImageFiles.Encode(copy, ExportFormat.Png);
        Assert.Equal(16, encoded[24]);
        using var input = new MemoryStream(encoded);
        using var decoded = Png16Codec.TryDecode(input)!;
        var output = new PixelBuffer(decoded);
        Assert.Equal(512, Enumerable.Range(0, 512).Select(x => output.Read(x, 0).R).Distinct().Count());
        for (var x = 0; x < 512; x++) Assert.InRange(Math.Abs(output.Read(x, 0).R * 65535 - 24000 - x), 0, .02);
        using var display = Pixels.DisplayCopy(source);
        Assert.InRange(Enumerable.Range(0, 512).Select(x => display.GetPixel(x, 0).Red).Distinct().Count(), 2, 4);
    }

    [Fact]
    public void Split_PNG_image_data_is_read_across_chunks_and_every_checksum_is_validated()
    {
        var bytes = File.ReadAllBytes(Fixture(6, false));
        using var original = new MemoryStream(bytes);
        using var expected = Png16Codec.TryDecode(original)!;
        using var split = new MemoryStream();
        split.Write(bytes.AsSpan(0, 8));
        long lastChecksum = -1;
        for (var offset = 8; offset < bytes.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset, 4));
            var kind = bytes.AsSpan(offset + 4, 4);
            var payload = bytes.AsSpan(offset + 8, length);
            if (kind.SequenceEqual("IDAT"u8) && length > 1)
            {
                WriteImageData(split, payload[..1]);
                WriteImageData(split, []);
                WriteImageData(split, payload[1..]);
                lastChecksum = split.Position - 1;
            }
            else split.Write(bytes.AsSpan(offset, length + 12));
            offset += length + 12;
        }
        Assert.True(lastChecksum >= 0);
        var end = split.Position;
        split.WriteByte(42);
        split.Position = 0;
        using var actual = Png16Codec.TryDecode(split)!;
        Assert.Equal(expected.Bytes, actual.Bytes);
        Assert.Equal(end, split.Position);

        split.GetBuffer()[lastChecksum] ^= 1;
        split.Position = 0;
        Assert.Throws<InvalidDataException>(() => Png16Codec.TryDecode(split));
    }

    private static void WriteImageData(Stream output, ReadOnlySpan<byte> payload)
    {
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(field, payload.Length);
        output.Write(field);
        output.Write("IDAT"u8);
        output.Write(payload);
        BinaryPrimitives.WriteUInt32BigEndian(field, Png16Codec.Crc("IDAT"u8, payload));
        output.Write(field);
    }

    [Fact]
    public void Damaged_16_bit_chunk_is_refused_and_an_8_bit_stream_is_left_for_the_normal_decoder()
    {
        var bytes = File.ReadAllBytes(Fixture(6, false));
        bytes[30] ^= 1;
        using var corrupt = new MemoryStream(bytes);
        Assert.Throws<InvalidDataException>(() => Png16Codec.TryDecode(corrupt));
        using var eight = Pixels.NewColor(4, 4);
        using var input = new MemoryStream(ImageFiles.Encode(eight, ExportFormat.Png));
        Assert.Null(Png16Codec.TryDecode(input));
        Assert.Equal(0, input.Position);
        using var decoded = ImageFiles.Load(input);
        Assert.Equal(4, decoded.Width);
    }
    [Fact]
    public void Every_RGBA16_channel_and_alpha_value_survives_all_scanline_filters_byte_exact()
    {
        const int width = 512, height = 128;
        using var expected = Pixels.NewColor(width, height, ColorDepth.Sixteen);
        var pixels = new PixelBuffer(expected);
        using var raw = new MemoryStream();
        var row = new byte[width * 8]; var previous = new byte[row.Length]; var filtered = new byte[row.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var index = y * width + x;
                var r = (ushort)index; var g = (ushort)(index ^ 65535);
                var b = (ushort)((index * 97) & 65535); var alpha = (ushort)((index * 257) & 65535);
                BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(x * 8), r);
                BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(x * 8 + 2), g);
                BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(x * 8 + 4), b);
                BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(x * 8 + 6), alpha);
                var a = alpha / 65535f;
                pixels.Write(x, y, new(r / 65535f * a, g / 65535f * a, b / 65535f * a, a));
            }
            var filter = y % 5;
            for (var i = 0; i < row.Length; i++)
            {
                int left = i >= 8 ? row[i - 8] : 0, above = previous[i], diagonal = i >= 8 ? previous[i - 8] : 0;
                var prediction = filter switch { 0 => 0, 1 => left, 2 => above, 3 => (left + above) / 2, _ => Predict(left, above, diagonal) };
                filtered[i] = unchecked((byte)(row[i] - prediction));
            }
            raw.WriteByte((byte)filter); raw.Write(filtered); row.CopyTo(previous, 0);
        }
        using var compressed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        { raw.Position = 0; raw.CopyTo(zlib); }
        using var png = new MemoryStream(); png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var header = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(header, width); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 16; header[9] = 6;
        Chunk("IHDR"u8, header); Chunk("IDAT"u8, compressed.ToArray()); Chunk("IEND"u8, []);
        png.Position = 0; using var actual = Png16Codec.TryDecode(png, preserveProfile: true)!;
        Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()), "Filtered PNG changed a float sample");
        void Chunk(ReadOnlySpan<byte> kind, ReadOnlySpan<byte> payload)
        {
            Span<byte> field = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(field, payload.Length); png.Write(field);
            png.Write(kind); png.Write(payload); BinaryPrimitives.WriteUInt32BigEndian(field, Png16Codec.Crc(kind, payload)); png.Write(field);
        }
        static int Predict(int left, int above, int diagonal)
        {
            var p = left + above - diagonal;
            var a = Math.Abs(p - left); var b = Math.Abs(p - above); var c = Math.Abs(p - diagonal);
            return a <= b && a <= c ? left : b <= c ? above : diagonal;
        }
    }
    [Fact]
    public void PNG_CRC_matches_IEEE_vectors_and_bitwise_reference_for_unaligned_tails()
    {
        Assert.Equal(0xcbf43926u, Png16Codec.Crc([], "123456789"u8));
        Assert.Equal(0xae426082u, Png16Codec.Crc("IEND"u8, []));
        var data = new byte[131104];
        for (var i = 0; i < data.Length; i++) data[i] = (byte)((i * 37) ^ (i >> 3));
        foreach (var length in Enumerable.Range(0, 40).Concat(new[] { 63, 64, 65, 255, 256, 257, 1023, 1024, 1025, 65535, 65536, 65537, 131089 }))
        for (var offset = 0; offset < 8; offset++)
        {
            var payload = data.AsSpan(offset, length);
            var expected = ~Bits(Bits(0xffffffffu, "IDAT"u8), payload);
            Assert.Equal(expected, Png16Codec.Crc("IDAT"u8, payload));
        }
        static uint Bits(uint crc, ReadOnlySpan<byte> bytes)
        {
            foreach (var value in bytes)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
            }
            return crc;
        }
    }
}
