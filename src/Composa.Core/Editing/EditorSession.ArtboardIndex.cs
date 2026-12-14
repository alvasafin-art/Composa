using Composa.Model;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    private ArtboardIndex? artboardIndex;

    private void ArtboardLayoutChanged()
    {
        artboardIndex = null;
        ArtboardLayoutRevision++;
    }

    /// <summary>Finds artboards intersecting a rectangle in project coordinates, in paint order.</summary>
    public IReadOnlyList<Artboard> ArtboardsIn(SKRect bounds)
    {
        if (project == null) return [];
        artboardIndex ??= new(Artboards);
        return artboardIndex.Find(Artboards, bounds);
    }

    // The tree stores indices and bounds only. Selecting an artboard swaps in an editable clone
    // at the same index, which queries then see without rebuilding the tree.
    private sealed class ArtboardIndex
    {
        private sealed record Node(SKRect Bounds, int Index, Node? Left = null, Node? Right = null);
        private readonly Dictionary<Guid, SKRectI> boundsById;
        private readonly Node root;

        public ArtboardIndex(IReadOnlyList<Artboard> boards)
        {
            boundsById = boards.ToDictionary(board => board.Id, board => board.Bounds);
            var leaves = boards.Select((board, index) => new Node(board.Bounds, index)).ToArray();
            root = Build(leaves.AsSpan());
        }

        public bool Matches(Artboard board) => boundsById.TryGetValue(board.Id, out var bounds) && bounds == board.Bounds;

        public IReadOnlyList<Artboard> Find(IReadOnlyList<Artboard> boards, SKRect bounds)
        {
            var indices = new List<int>();
            Visit(root);
            indices.Sort();
            return indices.Select(index => boards[index]).ToArray();

            void Visit(Node node)
            {
                if (!node.Bounds.IntersectsWith(bounds)) return;
                if (node.Left == null) { indices.Add(node.Index); return; }
                Visit(node.Left);
                Visit(node.Right!);
            }
        }

        private static Node Build(Span<Node> nodes)
        {
            if (nodes.Length == 1) return nodes[0];
            var bounds = nodes[0].Bounds;
            foreach (var node in nodes[1..]) bounds = SKRect.Union(bounds, node.Bounds);
            if (bounds.Width >= bounds.Height)
                nodes.Sort(static (a, b) => a.Bounds.MidX.CompareTo(b.Bounds.MidX));
            else
                nodes.Sort(static (a, b) => a.Bounds.MidY.CompareTo(b.Bounds.MidY));
            var middle = nodes.Length / 2;
            return new(bounds, -1, Build(nodes[..middle]), Build(nodes[middle..]));
        }
    }
}
