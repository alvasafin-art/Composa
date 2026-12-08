using System.Numerics;
using System.Runtime.CompilerServices;

namespace Composa.Vision;

/// <summary>The camera-space surface sampled by the depth model. Edges connect depth-continuous neighbours.</summary>
internal sealed class StampGeometry
{
    private static readonly ConditionalWeakTable<MoGeMap, StampGeometry> cache = new();
    public static StampGeometry For(MoGeMap map) => cache.GetValue(map, m => new(m));
    public readonly int Width, Height;
    public readonly float Focal, Aspect;
    internal readonly Vector3[] Points, Normals;
    internal readonly byte[] Edges;
    internal static readonly int[] DX = [-1, 1, 0, 0], DY = [0, 0, -1, 1];
    private readonly object chartLock = new();
    private (Vector2 Center, float Extent, StampChart Chart)? lastChart;
    private StampGeometry? gestureGeometry;

    internal StampGeometry Level(bool interactive)
    {
        if (!interactive || Math.Max(Width, Height) <= 128) return this;
        return LazyInitializer.EnsureInitialized(ref gestureGeometry, () => new StampGeometry(this));
    }

    private StampGeometry(StampGeometry source)
    {
        float scale = 128f / Math.Max(source.Width, source.Height);
        Width = Math.Max(1, (int)MathF.Round(source.Width * scale));
        Height = Math.Max(1, (int)MathF.Round(source.Height * scale));
        Aspect = source.Aspect;
        Focal = source.Focal;
        Points = new Vector3[Width * Height];
        Normals = new Vector3[Points.Length];
        Edges = new byte[Points.Length];
        int SourceIndex(int x, int y) => (int)((y + .5f) * source.Height / Height) * source.Width +
            (int)((x + .5f) * source.Width / Width);
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            int i = y * Width + x, from = SourceIndex(x, y);
            float z = source.Points[from].Z;
            Points[i] = new Vector3(((x + .5f) / Height - Aspect / 2) / Focal,
                ((y + .5f) / Height - .5f) / Focal, 1) * z;
            Normals[i] = source.Normals[from];
            if (x + 1 < Width) Join(i + 1, SourceIndex(x + 1, y), 1, 1);
            if (y + 1 < Height) Join(i + Width, SourceIndex(x, y + 1), source.Width, 3);

            void Join(int neighbour, int end, int stride, int bit)
            {
                for (int k = from; k < end; k += stride)
                    if ((source.Edges[k] & (1 << bit)) == 0) return;
                Edges[i] |= (byte)(1 << bit);
                Edges[neighbour] |= (byte)(1 << (bit ^ 1));
            }
        }
    }

    internal StampChart Chart(Vector2 center, float extent)
    {
        lock (chartLock)
        {
            if (lastChart is { } last && last.Center == center && last.Extent == extent) return last.Chart;
            var chart = new StampChart(this, center, extent);
            lastChart = (center, extent, chart);
            return chart;
        }
    }

    private StampGeometry(MoGeMap map)
    {
        Width = map.Width;
        Height = map.Height;
        Focal = map.Focal / Height;
        Aspect = Width / (float)Height;
        int count = Width * Height;
        Points = new Vector3[count];
        Normals = new Vector3[count];
        Edges = new byte[count];
        var inverse = Array.ConvertAll(map.Depth, z => float.IsFinite(z) && z > 0 ? 1 / z : 0);

        var filled = RepairMissing(inverse);
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            int i = y * Width + x;
            float z = filled[i];
            if (z <= 0) continue;
            if (x+1 < Width) Connect(i, i+1, 1, x>0, x+2<Width);
            if (y+1 < Height) Connect(i, i+Width, 3, y>0, y+2<Height);
        }
        // Differentiate a band-limited surface. A symmetric binomial filter keeps
        // affine inverse depth exact, including beside a cut where one tap is missing.
        var smoothed = (float[])filled.Clone();
        for (int i=0;i<count;i++)
            if ((Edges[i]&3)==3) smoothed[i]=(filled[i-1]+2*filled[i]+filled[i+1])*.25f;
        for (int i=0;i<count;i++)
        {
            float inv=(Edges[i]&12)==12 ? (smoothed[i-Width]+2*smoothed[i]+smoothed[i+Width])*.25f : smoothed[i];
            if (inv>0) Points[i]=new Vector3((i%Width+.5f-Width*.5f)/map.Focal,(i/Width+.5f-Height*.5f)/map.Focal,1)/inv;
        }
        var normalWeight = new float[count];
        for (int i = 0; i < count; i++)
        {
            if (filled[i] <= 0) continue;
            Vector3 Tangent(int dir, int stride)
            {
                var a = (Edges[i] & (1<<dir)) != 0 ? Points[i-stride] : Points[i];
                var b = (Edges[i] & (2<<dir)) != 0 ? Points[i+stride] : Points[i];
                return b-a;
            }
            var n = Vector3.Cross(Tangent(0,1), Tangent(2,Width));
            var geometric = n.LengthSquared()>1e-24f ? Vector3.Normalize(n) : Vector3.UnitZ;
            // MoGe predicts a normal independently of depth. Where both normals
            // agree, prefer the prediction to differentiating quantized depth.
            var predicted = new Vector3(map.Normal[3*i],map.Normal[3*i+1],map.Normal[3*i+2]);
            float length = predicted.Length();
            if (length > .1f && float.IsFinite(length))
            {
                predicted /= length;
                if (Vector3.Dot(predicted,geometric)<0) predicted = -predicted;
                float agreement = Vector3.Dot(predicted,geometric);
                normalWeight[i]=Math.Clamp((agreement-.75f)/.2f,0,1);
                geometric = Vector3.Normalize(Vector3.Lerp(geometric,predicted,normalWeight[i]));
            }
            Normals[i]=geometric;
        }
        var metric = FuseDepth(filled, normalWeight, map.Focal);
        for (int i=0;i<count;i++)
            if(metric[i]>0) Points[i]=new Vector3((i%Width+.5f-Width*.5f)/map.Focal,
                (i/Width+.5f-Height*.5f)/map.Focal,1)/metric[i];

        void Connect(int i, int j, int bit, bool before, bool after)
        {
            if (filled[j] <= 0) return;
            int step = j-i;
            float delta = filled[j]-filled[i];
            // Inverse depth is affine on a plane. A steep but consistent slope is continuous.
            float error = Math.Abs(delta);
            if (before && filled[i-step]>0) error = Math.Min(error, Math.Abs(delta-(filled[i]-filled[i-step])));
            if (after && filled[j+step]>0) error = Math.Min(error, Math.Abs(delta-(filled[j+step]-filled[j])));
            if (error > .035f*Math.Min(filled[i], filled[j])) return;
            Edges[i] |= (byte)(1<<bit);
            Edges[j] |= (byte)(1<<(bit^1));
        }
    }

    // Screened normal integration: measured depth fixes the low frequencies;
    // predicted normals recover sub-patch slopes without amplifying depth noise.
    private float[] FuseDepth(float[] measured,float[] confidence,float focal)
    {
        if(!confidence.Any(w=>w>0)) return measured;
        var slopes=new Vector2[measured.Length];
        var rhs=new float[measured.Length];
        for(int i=0;i<measured.Length;i++)
        {
            var n=Normals[i];
            float facing=n.X*(i%Width+.5f-Width*.5f)/focal+n.Y*(i/Width+.5f-Height*.5f)/focal+n.Z;
            if(facing<=.1f) {confidence[i]=0;continue;}
            slopes[i]=new Vector2(n.X,n.Y)*(measured[i]/(focal*facing));
        }
        void Constrain(int i,int j,float gradient)
        {
            float error=Math.Min(confidence[i],confidence[j])*(gradient-(measured[j]-measured[i]));
            rhs[i]-=error;rhs[j]+=error;
        }
        for(int i=0;i<rhs.Length;i++)
        {
            if((Edges[i]&2)!=0) Constrain(i,i+1,(slopes[i].X+slopes[i+1].X)*.5f);
            if((Edges[i]&8)!=0) Constrain(i,i+Width,(slopes[i].Y+slopes[i+Width].Y)*.5f);
        }
        // Positive screening makes the system nonsingular on every component.
        var correction=new float[rhs.Length];
        var direction=(float[])rhs.Clone();
        var product=new float[rhs.Length];
        double norm=rhs.Sum(v=>(double)v*v), tolerance=norm*1e-7;
        for(int pass=0;pass<96 && norm>tolerance;pass++)
        {
            double den=0;
            for(int i=0;i<rhs.Length;i++)
            {
                int e=Edges[i];float d=direction[i],v=d/64;
                if((e&1)!=0) v+=d-direction[i-1];
                if((e&2)!=0) v+=d-direction[i+1];
                if((e&4)!=0) v+=d-direction[i-Width];
                if((e&8)!=0) v+=d-direction[i+Width];
                product[i]=v;den+=(double)v*d;
            }
            if(!(den>0)) break;
            float alpha=(float)(norm/den); double next=0;
            for(int i=0;i<rhs.Length;i++)
            {
                correction[i]+=alpha*direction[i];rhs[i]-=alpha*product[i];
                next+=(double)rhs[i]*rhs[i];
            }
            float beta=(float)(next/norm);
            for(int i=0;i<rhs.Length;i++) direction[i]=rhs[i]+beta*direction[i];
            norm=next;
        }
        for(int i=0;i<correction.Length;i++)
            correction[i]=measured[i]>0 && measured[i]+correction[i]>0 ? measured[i]+correction[i] : measured[i];
        return correction;
    }

    // A narrow, enclosed gap in the prediction can be reconstructed when two
    // independent sections of the surrounding sheet agree on its inverse depth.
    // Open cuts and measured foreground depths remain visibility boundaries.
    private float[] RepairMissing(float[] inverse)
    {
        var outside = new bool[inverse.Length];
        var queue = new Queue<int>();
        void Visit(int x, int y)
        {
            if ((uint)x>=Width || (uint)y>=Height) return;
            int i=y*Width+x;
            if (inverse[i]>0 || outside[i]) return;
            outside[i]=true;
            queue.Enqueue(i);
        }
        for(int x=0;x<Width;x++) { Visit(x,0); Visit(x,Height-1); }
        for(int y=0;y<Height;y++) { Visit(0,y); Visit(Width-1,y); }
        while(queue.TryDequeue(out int i))
            for(int k=0;k<4;k++) Visit(i%Width+DX[k],i/Width+DY[k]);
        var result=(float[])inverse.Clone();
        (int X,int Y)[] axes=[(1,0),(0,1),(1,1),(1,-1)];
        for(int i=0;i<result.Length;i++)
        {
            if(inverse[i]>0 || outside[i]) continue;
            int x=i%Width,y=i/Width,count=0;
            float sum=0,low=float.MaxValue,high=0;
            foreach(var (dx,dy) in axes)
            {
                float Find(int sign,out int distance)
                {
                    for(distance=1;distance<=3;distance++)
                    {
                        int px=x+sign*distance*dx, py=y+sign*distance*dy;
                        if((uint)px>=Width || (uint)py>=Height) break;
                        if(inverse[py*Width+px]>0) return inverse[py*Width+px];
                    }
                    return 0;
                }
                float a=Find(-1,out int da), b=Find(1,out int db);
                if(a<=0 || b<=0 || Math.Abs(a-b)>.035f*Math.Min(a,b)) continue;
                float d=(a*db+b*da)/(da+db);
                low=Math.Min(low,d); high=Math.Max(high,d); sum+=d; count++;
            }
            if(count>=2 && high-low<.035f*low) result[i]=sum/count;
        }
        return result;
    }

    internal int Index(Vector2 p) => Math.Clamp((int)(p.Y*Height),0,Height-1)*Width +
        Math.Clamp((int)(p.X*Height),0,Width-1);
    public float Inverse(Vector2 p) => Points[Index(p)].Z is > 0 and var z ? 1/z : 0;
}
