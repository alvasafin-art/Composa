using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace Composa.App.AI;

internal static partial class PixelPerfect
{
    // Fit on alternating 48px cells, validate on the other half. A changed object
    // alone shouldn't be able to drag the rest of the frame along with it.
    private static Mat? Register(Mat source, Mat edit, CancellationToken token)
    {
        if (Math.Min(edit.Width, edit.Height) < 16) return null;
        using var sift = SIFT.Create(nFeatures: 6000, contrastThreshold: .022);
        using var gray = new Mat();
        using var a = new Mat();
        using var b = new Mat();
        Cv2.CvtColor(source, gray, ColorConversionCodes.RGBA2GRAY);
        sift.DetectAndCompute(gray, null, out var targets, a);
        if (targets.Length < 30) return null;
        token.ThrowIfCancellationRequested();
        Cv2.CvtColor(edit, gray, ColorConversionCodes.RGBA2GRAY);
        sift.DetectAndCompute(gray, null, out var features, b);
        if (features.Length < 30) return null;
        using var matcher = new BFMatcher(NormTypes.L2);
        var train = new List<Point2f>();
        var dest = new List<Point2f>();
        var check = new List<(Point2f From, Point2f To)>();
        foreach (var pair in matcher.KnnMatch(b, a, 2))
        {
            if (pair.Length != 2 || pair[0].Distance >= .76 * pair[1].Distance) continue;
            var p = features[pair[0].QueryIdx].Pt;
            var q = targets[pair[0].TrainIdx].Pt;
            if (((int)(p.X / 48) + (int)(p.Y / 48)) % 2 == 0)
            {
                train.Add(p);
                dest.Add(q);
            }
            else check.Add((p, q));
        }
        token.ThrowIfCancellationRequested();
        if (train.Count + check.Count < 26 || Math.Min(train.Count, check.Count) < 10) return null;
        using var from = InputArray.Create(train.ToArray());
        using var to = InputArray.Create(dest.ToArray());
        using var affine = Cv2.EstimateAffinePartial2D(from, to, null, ransacReprojThreshold: 2);
        using var perspective = Cv2.FindHomography(from, to, HomographyMethods.Ransac, 2.5);
        double Error(Mat? matrix)
        {
            var points = check.Select(v => v.From).ToArray();
            if (matrix != null) points = Cv2.PerspectiveTransform(points, matrix);
            return Median(points.Select((p, i) => (float)p.DistanceTo(check[i].To)).ToArray());
        }

        var best = Error(null);
        Mat? chosen = null;
        Point2f[] corners = [new(0,0), new(edit.Width,0), new(0,edit.Height), new(edit.Width,edit.Height)];
        using var similarity = Mat.Eye(3, 3, MatType.CV_64F).ToMat();
        if (affine != null && !affine.Empty())
        {
            using var rows = similarity.RowRange(0, 2);
            affine.CopyTo(rows);
        }
        foreach (var candidate in new[] { similarity, perspective })
        {
            if (candidate == null || candidate.Empty() || !Cv2.CheckRange(candidate)) continue;
            var warped = Cv2.PerspectiveTransform(corners, candidate);
            if (warped.Where((v, i) => v.DistanceTo(corners[i]) > .045 * Math.Min(edit.Width, edit.Height)).Any()) continue;
            var error = Error(candidate);
            if (error < best * .84 && best - error > .16 && error < 1.8)
            {
                chosen = candidate;
                best = error;
            }
        }
        return chosen?.Clone();
    }
}
