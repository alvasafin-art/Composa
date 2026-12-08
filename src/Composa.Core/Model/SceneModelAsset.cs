using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Model;

internal enum GlbAlpha { Opaque, Mask, Blend }
internal sealed record GlbTexture(SKBitmap Pixels, int WrapS, int WrapT, bool Nearest);
internal sealed record GlbMaterial(Vector4 Color, GlbTexture? Texture, bool Unlit, bool DoubleSided, GlbAlpha Alpha, float Cutoff);
internal readonly record struct GlbVertex(Vector3 Position, Vector3 Normal, Vector2 Uv);
internal sealed record GlbPrimitive(GlbVertex[] Vertices, int[] Indices, GlbMaterial Material);

/// <summary>A bounded, self-contained static GLB. CMPS embeds the exact imported file.</summary>
public sealed class SceneModelAsset
{
    public const int MaxFileSize = 64 * 1024 * 1024;
    private const int MaxTriangles = 1_000_000;
    private const int MaxVertices = 500_000;
    private static readonly GlbMaterial DefaultMaterial = new(Vector4.One, null, false, false, GlbAlpha.Opaque, .5f);
    private readonly byte[] data;
    internal IReadOnlyList<GlbPrimitive> Primitives { get; }
    public ReadOnlyMemory<byte> Data => data;
    public Vector3 Minimum { get; }
    public Vector3 Maximum { get; }
    public int Triangles { get; }
    public int Materials { get; }
    public int Textures { get; }
    internal IEnumerable<SKBitmap> Bitmaps => Primitives.Select(mesh => mesh.Material.Texture?.Pixels).OfType<SKBitmap>().Distinct();

    private SceneModelAsset(byte[] bytes, List<GlbPrimitive> primitives)
    {
        data = bytes;
        Primitives = primitives;
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        foreach (var primitive in primitives)
            foreach (var index in primitive.Indices)
            {
                var point = primitive.Vertices[index].Position;
                minimum = Vector3.Min(minimum, point);
                maximum = Vector3.Max(maximum, point);
            }
        Minimum = minimum;
        Maximum = maximum;
        Triangles = primitives.Sum(mesh => mesh.Indices.Length / 3);
        Materials = primitives.Select(mesh => mesh.Material).Distinct().Count();
        Textures = primitives.Select(mesh => mesh.Material.Texture?.Pixels).OfType<SKBitmap>().Distinct().Count();
        if (Triangles < 1 || (Maximum - Minimum).LengthSquared() < 1e-12f)
            throw new InvalidDataException("The GLB has no drawable triangle geometry.");
    }

    public static async Task<SceneModelAsset> OpenAsync(string path, CancellationToken cancellation = default)
    {
        await using var file = File.OpenRead(path);
        if (file.Length is < 28 or > MaxFileSize) throw new InvalidDataException("The GLB size is outside the supported limit.");
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
        return Parse(bytes);
    }

    public static SceneModelAsset Read(Stream file, long length)
    {
        if (length is < 28 or > MaxFileSize) throw new InvalidDataException("The GLB size is outside the supported limit.");
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        return Parse(bytes);
    }

    private static SceneModelAsset Parse(byte[] bytes)
    {
        var decoded = new Dictionary<int, SKBitmap>();
        try
        {
            uint Word(int i) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i, 4));
            if (Word(0) != 0x46546c67 || Word(4) != 2 || Word(8) != bytes.Length || Word(16) != 0x4e4f534a)
                throw new InvalidDataException("Choose a valid binary glTF 2.0 (.glb).");
            var jsonLength = checked((int)Word(12));
            var binaryAt = checked(20 + jsonLength);
            if (jsonLength < 4 || jsonLength % 4 != 0 || binaryAt > bytes.Length - 8 || Word(binaryAt + 4) != 0x004e4942)
                throw new InvalidDataException("The GLB must contain JSON and an embedded binary buffer.");
            var binaryLength = checked((int)Word(binaryAt));
            if (binaryLength % 4 != 0 || binaryAt + 8L + binaryLength != bytes.Length)
                throw new InvalidDataException("The GLB binary chunk length is invalid.");
            var binary = bytes.AsMemory(binaryAt + 8, binaryLength);
            using var json = JsonDocument.Parse(bytes.AsMemory(20, jsonLength), new JsonDocumentOptions { MaxDepth = 48 });
            var root = json.RootElement;
            if (root.GetProperty("asset").GetProperty("version").GetString() != "2.0")
                throw new InvalidDataException("Only binary glTF 2.0 is supported.");
            if (Items(root, "animations", 128).Length != 0 || Items(root, "skins", 128).Length != 0)
                throw new InvalidDataException("Choose a static GLB without animation or skinning.");
            if (Items(root, "extensionsRequired", 64).Any(extension => extension.GetString() != "KHR_materials_unlit"))
                throw new InvalidDataException("The GLB requires an unsupported extension.");
            var buffers = Items(root, "buffers", 1);
            if (buffers.Length != 1 || buffers[0].TryGetProperty("uri", out _) ||
                binary.Length - RequiredInt(buffers[0], "byteLength") is < 0 or > 3)
                throw new InvalidDataException("The GLB must use a single embedded binary buffer.");
            var views = Items(root, "bufferViews", 20_000);
            var accessors = Items(root, "accessors", 20_000);
            var samplers = Items(root, "samplers", 128);
            var imageInfos = Items(root, "images", 128);
            var textures = Items(root, "textures", 128);
            var materials = Items(root, "materials", 256);
            var nodes = Items(root, "nodes", 4096);
            var meshes = Items(root, "meshes", 4096);
            var scenes = Items(root, "scenes", 64);
            var primitives = new List<GlbPrimitive>();
            var materialCache = new Dictionary<int, GlbMaterial>();
            var visited = new HashSet<int>();
            var triangles = 0;
            var vertices = 0;
            var texturePixels = 0L;
            foreach (var node in Items(At(scenes, Int(root, "scene", 0)), "nodes", 4096))
                ReadNode(node.GetInt32(), Matrix4x4.Identity, 0);
            return new SceneModelAsset(bytes, primitives);

            void ReadNode(int index, Matrix4x4 parent, int depth)
            {
                if (depth > 40 || !visited.Add(index)) throw new InvalidDataException("Invalid GLB node hierarchy.");
                var node = At(nodes, index);
                var world = Transform(node) * parent;
                if (!Matrix4x4.Invert(world, out var inverse))
                    throw new InvalidDataException("A GLB node has a singular transform.");
                if (TryInt(node, "mesh", out var mesh))
                {
                    foreach (var item in Items(At(meshes, mesh), "primitives", 8192))
                    {
                        if (Int(item, "mode", 4) != 4 || item.TryGetProperty("targets", out _) ||
                            item.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("KHR_draco_mesh_compression", out _))
                            throw new InvalidDataException("Use static triangle meshes with ordinary position buffers.");
                        var attrs = item.GetProperty("attributes");
                        var positions = ReadAccessor(RequiredInt(attrs, "POSITION"), "VEC3", MaxVertices - vertices);
                        if (positions.Type != 5126 || positions.Normalized) throw new InvalidDataException("GLB position data must use floating point.");
                        vertices += positions.Count;
                        var hasNormal = TryInt(attrs, "NORMAL", out var normalsIndex);
                        var hasUv = TryInt(attrs, "TEXCOORD_0", out var uvIndex);
                        var normals = hasNormal ? ReadAccessor(normalsIndex, "VEC3", positions.Count) : default;
                        var uv = hasUv ? ReadAccessor(uvIndex, "VEC2", positions.Count) : default;
                        if (hasNormal && (normals.Count != positions.Count || normals.Type != 5126) || hasUv && uv.Count != positions.Count)
                            throw new InvalidDataException("GLB vertex attribute counts or types are invalid.");
                        var material = TryInt(item, "material", out var mat) ? ReadMaterial(mat) : DefaultMaterial;
                        if (material.Texture != null && !hasUv) throw new InvalidDataException("A textured GLB material needs TEXCOORD_0.");
                        var values = new GlbVertex[positions.Count];
                        var normalMatrix = Matrix4x4.Transpose(inverse);
                        for (var i = 0; i < values.Length; i++)
                        {
                            var point = Vector3.Transform(positions.Vector(i), world);
                            if (!Finite(point) || point.LengthSquared() > 1e14f) throw new InvalidDataException("Invalid GLB position.");
                            var normal = hasNormal ? Vector3.TransformNormal(normals.Vector(i), normalMatrix) : Vector3.Zero;
                            if (!Finite(normal)) throw new InvalidDataException("Invalid GLB normal.");
                            var coords = material.Texture != null ? uv.Vector(i) : Vector3.Zero;
                            if (!Finite(coords) || MathF.Abs(coords.X) > 10000 || MathF.Abs(coords.Y) > 10000)
                                throw new InvalidDataException("Invalid GLB texture coordinates.");
                            values[i] = new(point, normal, new(coords.X, coords.Y));
                        }
                        var maxIndices = (MaxTriangles - triangles) * 3;
                        int[] indices;
                        if (TryInt(item, "indices", out var n))
                        {
                            var source = ReadAccessor(n, "SCALAR", maxIndices);
                            if (source.Type is not (5121 or 5123 or 5125) || source.Normalized)
                                throw new InvalidDataException("Unsupported GLB triangle index data.");
                            indices = new int[source.Count];
                            for (var i = 0; i < indices.Length; i++) indices[i] = checked((int)source.Integer(i));
                        }
                        else indices = Enumerable.Range(0, positions.Count).ToArray();
                        if (indices.Length % 3 != 0 || indices.Length > maxIndices || indices.Any(i => (uint)i >= values.Length))
                            throw new InvalidDataException("GLB triangle indices or geometry counts are invalid.");
                        if (world.GetDeterminant() < 0)
                            for (var i = 0; i < indices.Length; i += 3) (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
                        primitives.Add(new(values, indices, material));
                        triangles += indices.Length / 3;
                    }
                }
                foreach (var child in Items(node, "children", 4096)) ReadNode(child.GetInt32(), world, depth + 1);
            }

            (ReadOnlyMemory<byte> Data, int Stride) View(int index)
            {
                var value = At(views, index);
                var offset = Int(value, "byteOffset", 0);
                var length = RequiredInt(value, "byteLength");
                var stride = Int(value, "byteStride", 0);
                if (Int(value, "buffer", 0) != 0 || offset < 0 || length <= 0 || offset + (long)length > binary.Length)
                    throw new InvalidDataException("Invalid embedded GLB buffer view.");
                return (binary.Slice(offset, length), stride);
            }

            Accessor ReadAccessor(int index, string shape, int maximum)
            {
                var item = At(accessors, index);
                if (item.GetProperty("type").GetString() != shape || item.TryGetProperty("sparse", out _))
                    throw new InvalidDataException("Sparse or unexpected GLB vertex data.");
                var type = RequiredInt(item, "componentType");
                var count = RequiredInt(item, "count");
                var offset = Int(item, "byteOffset", 0);
                var step = type switch { 5121 => 1, 5123 => 2, 5125 or 5126 => 4, _ => 0 };
                var size = shape == "VEC3" ? 3 : shape == "VEC2" ? 2 : 1;
                var normalized = Flag(item, "normalized");
                var (memory, stride) = View(RequiredInt(item, "bufferView"));
                var width = step * size;
                if (stride == 0) stride = width;
                if (count > maximum) throw new InvalidDataException($"GLB geometry exceeds the supported limit of {MaxVertices:N0} vertices or {MaxTriangles:N0} triangles.");
                if (step == 0 || count < 1 || offset < 0 || stride < width || stride > 252 ||
                    offset % step != 0 || stride % step != 0 || offset + (count - 1L) * stride + width > memory.Length ||
                    shape == "VEC2" && type != 5126 && (type is not (5121 or 5123) || !normalized))
                    throw new InvalidDataException("Invalid GLB accessor range or component type.");
                return new(memory[offset..], stride, count, size, type, step, normalized);
            }

            GlbMaterial ReadMaterial(int index)
            {
                if (materialCache.TryGetValue(index, out var material)) return material;
                var item = At(materials, index);
                var pbr = item.TryGetProperty("pbrMetallicRoughness", out var p) ? p : default;
                var values = Numbers(pbr, "baseColorFactor", [1, 1, 1, 1]);
                if (values.Any(v => v < 0 || v > 1)) throw new InvalidDataException("Invalid GLB base color.");
                GlbTexture? texture = null;
                if (pbr.ValueKind != JsonValueKind.Undefined && pbr.TryGetProperty("baseColorTexture", out var info))
                {
                    if (Int(info, "texCoord", 0) != 0 || info.TryGetProperty("extensions", out _))
                        throw new InvalidDataException("Only untransformed texture coordinates TEXCOORD_0 are supported.");
                    var binding = At(textures, RequiredInt(info, "index"));
                    var imageIndex = RequiredInt(binding, "source");
                    if (!decoded.TryGetValue(imageIndex, out var bitmap))
                    {
                        var image = At(imageInfos, imageIndex);
                        if (image.TryGetProperty("uri", out _) || image.GetProperty("mimeType").GetString() is not ("image/png" or "image/jpeg"))
                            throw new InvalidDataException("Embed PNG or JPEG textures in the GLB.");
                        var memory = View(RequiredInt(image, "bufferView")).Data;
                        using var encoded = SKData.CreateCopy(memory.Span);
                        using var codec = SKCodec.Create(encoded);
                        if (codec == null || codec.Info.Width < 1 || codec.Info.Height < 1 || codec.Info.Width > 4096 || codec.Info.Height > 4096 ||
                            (texturePixels += (long)codec.Info.Width * codec.Info.Height) > 24_000_000)
                            throw new InvalidDataException("The GLB texture data exceeds the supported dimensions.");
                        using var source = SKBitmap.Decode(codec) ?? throw new InvalidDataException("A GLB texture is damaged.");
                        bitmap = Pixels.NewColor(source.Width, source.Height);
                        using (var canvas = new SKCanvas(bitmap)) canvas.DrawImage(Pixels.ImageOf(source), 0, 0);
                        decoded.Add(imageIndex, bitmap);
                    }
                    var sampler = TryInt(binding, "sampler", out var s) ? At(samplers, s) : default;
                    texture = new(bitmap, Wrap(sampler, "wrapS"), Wrap(sampler, "wrapT"), Int(sampler, "magFilter", 9729) == 9728);
                }
                var unlit = item.TryGetProperty("extensions", out var extra) && extra.TryGetProperty("KHR_materials_unlit", out _);
                var alpha = (item.TryGetProperty("alphaMode", out var mode) ? mode.GetString() : "OPAQUE") switch
                {
                    "OPAQUE" => GlbAlpha.Opaque,
                    "MASK" => GlbAlpha.Mask,
                    "BLEND" => GlbAlpha.Blend,
                    _ => throw new InvalidDataException("The GLB alpha mode is unrecognized.")
                };
                material = new(new Vector4(values[0], values[1], values[2], values[3]), texture, unlit, Flag(item, "doubleSided"), alpha,
                    item.TryGetProperty("alphaCutoff", out var clip) ? Math.Clamp(clip.GetSingle(), 0, 1) : .5f);
                return materialCache[index] = material;
            }
        }
        catch (Exception error)
        {
            foreach (var image in decoded.Values) image.Dispose();
            if (error is JsonException or ArgumentException or OverflowException or KeyNotFoundException or InvalidOperationException)
                throw new InvalidDataException("The GLB structure or binary data is invalid.", error);
            throw;
        }
    }

    private readonly record struct Accessor(ReadOnlyMemory<byte> Bytes, int Stride, int Count, int Width, int Type, int Step, bool Normalized)
    {
        public Vector3 Vector(int index) => new(Number(index, 0), Number(index, 1), Width > 2 ? Number(index, 2) : 0);
        public uint Integer(int i) => Type switch
        {
            5121 => Bytes.Span[i * Stride],
            5123 => BinaryPrimitives.ReadUInt16LittleEndian(Bytes.Span[(i * Stride)..]),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(Bytes.Span[(i * Stride)..])
        };
        private float Number(int index, int component)
        {
            var sample = Bytes.Span[(index * Stride + component * Step)..];
            return Type switch
            {
                5121 => sample[0] / 255f,
                5123 => BinaryPrimitives.ReadUInt16LittleEndian(sample) / 65535f,
                _ => BinaryPrimitives.ReadSingleLittleEndian(sample)
            };
        }
    }

    private static int Wrap(JsonElement value, string name) => Int(value, name, 10497) switch
    {
        10497 => 10497,
        33648 => 33648,
        33071 => 33071,
        _ => throw new InvalidDataException("Invalid texture wrap mode.")
    };

    private static Matrix4x4 Transform(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out _))
        {
            var a = Numbers(node, "matrix", new float[16]);
            if (a[3] != 0 || a[7] != 0 || a[11] != 0 || a[15] != 1) throw new InvalidDataException("GLB node transform must be affine.");
            return new(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11], a[12], a[13], a[14], a[15]);
        }
        var s = Numbers(node, "scale", [1, 1, 1]);
        var r = Numbers(node, "rotation", [0, 0, 0, 1]);
        var t = Numbers(node, "translation", [0, 0, 0]);
        var rotation = new Quaternion(r[0], r[1], r[2], r[3]);
        if (rotation.LengthSquared() < 1e-8f) throw new InvalidDataException("Invalid GLB quaternion.");
        return Matrix4x4.CreateScale(s[0], s[1], s[2]) * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation)) *
            Matrix4x4.CreateTranslation(t[0], t[1], t[2]);
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    private static JsonElement At(JsonElement[] items, int i) =>
        (uint)i < items.Length ? items[i] : throw new InvalidDataException("A GLB reference is out of range.");
    private static JsonElement[] Items(JsonElement parent, string name, int maximum)
    {
        if (!parent.TryGetProperty(name, out var property)) return [];
        if (property.GetArrayLength() > maximum) throw new InvalidDataException("The GLB exceeds a supported resource count.");
        return property.EnumerateArray().ToArray();
    }

    private static float[] Numbers(JsonElement value, string name, float[] fallback)
    {
        if (value.ValueKind == JsonValueKind.Undefined || !value.TryGetProperty(name, out var property)) return fallback;
        if (property.GetArrayLength() != fallback.Length) throw new InvalidDataException("Invalid GLB vector size.");
        var array = property.EnumerateArray().Select(component => component.GetSingle()).ToArray();
        if (array.Any(x => !float.IsFinite(x) || MathF.Abs(x) > 1e7f)) throw new InvalidDataException("Invalid GLB numeric value.");
        return array;
    }

    private static int RequiredInt(JsonElement value, string name) => value.GetProperty(name).GetInt32();
    private static int Int(JsonElement value, string name, int fallback) => TryInt(value, name, out var n) ? n : fallback;
    private static bool TryInt(JsonElement value, string name, out int n)
    {
        n = 0;
        if (value.ValueKind == JsonValueKind.Undefined || !value.TryGetProperty(name, out var item)) return false;
        n = item.GetInt32();
        return true;
    }
    private static bool Flag(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.GetBoolean();
}
