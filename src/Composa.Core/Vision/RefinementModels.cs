namespace Composa.Vision;

public sealed record RefinementModel(string Id, string Name, string File, string Sha256, long Bytes, string Licence, string Attribution, string Source, string Url)
    : OnnxModel(Id, Name, File, Sha256, Bytes, Licence, Attribution, Source, Url);
