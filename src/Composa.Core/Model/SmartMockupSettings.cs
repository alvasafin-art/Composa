using Composa.Editing;

namespace Composa.Model;

/// <summary>Photo association and planar coordinates for reopening Smart Mockup controls.</summary>
public sealed record SmartMockupSettings(Guid Receiver, MockupQuad Surface, double Lighting);
