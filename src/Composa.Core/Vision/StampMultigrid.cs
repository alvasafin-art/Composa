using System.Runtime.CompilerServices;
namespace Composa.Vision;

/// <summary>Galerkin V-cycle for a cut grid. Each coarse edge sums the fine
/// connections crossing its boundary, so no smoothing takes place across a cut.</summary>
internal sealed class StampMultigrid
{
    private readonly int width;
    private readonly int[] nodes, parent;
    private readonly float[] right, down, inverse;
    private readonly StampMultigrid? coarse;
    internal sealed class Scratch(int size, Scratch? next)
    {
        public readonly float[] Rhs = new float[size], Solution = new float[size];
        public readonly Scratch? Next = next;
    }

    internal Scratch? AllocateScratch() => coarse == null ? null : new(coarse.inverse.Length, coarse.AllocateScratch());

    private StampMultigrid(int width,int height,float[] right,float[] down,float[] pinned)
    {
        this.width=width; this.right=right; this.down=down;
        inverse=new float[right.Length];
        var active=new List<int>();
        for(int i=0;i<right.Length;i++)
        {
            float diagonal=pinned[i]+right[i]+down[i]+(i%width>0?right[i-1]:0)+(i>=width?down[i-width]:0);
            if(diagonal<=0) continue;
            inverse[i]=1/diagonal;active.Add(i);
        }
        nodes=active.ToArray();
        if(width==1 && height==1) {parent=[];return;}
        int cw=(width+1)/2,ch=(height+1)/2;
        var cr=new float[cw*ch];var cd=new float[cr.Length];var cp=new float[cr.Length];
        parent=new int[right.Length];
        foreach(int i in nodes)
        {
            int x=i%width,y=i/width,j=(y/2)*cw+x/2;
            parent[i]=j; cp[j]+=pinned[i];
            if((x&1)!=0) cr[j]+=right[i];
            if((y&1)!=0) cd[j]+=down[i];
        }
        coarse=new(cw,ch,cr,cd,cp);
    }

    public static StampMultigrid Create(int width,byte[] edges,int anchor)
    {
        var r=new float[edges.Length];var d=new float[r.Length];var pin=new float[r.Length];
        for(int i=0;i<r.Length;i++)
        {
            if((edges[i]&2)!=0) Link(i,i+1,r);
            if((edges[i]&8)!=0) Link(i,i+width,d);
        }
        return new(width,edges.Length/width,r,d,pin);
        void Link(int i,int j,float[] weights)
        {
            if(i==anchor) pin[j]++;
            else if(j==anchor) pin[i]++;
            else weights[i]=1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Apply(float[] rhs,float[] solution, Scratch? scratch)
    {
        foreach(int i in nodes)
        {
            float v=rhs[i];
            if(i>0) v+=right[i-1]*solution[i-1];
            if(i>=width) v+=down[i-width]*solution[i-width];
            solution[i]=v*inverse[i];
        }
        if(coarse==null) return;
        var coarseRhs = scratch!.Rhs;
        var coarseSolution = scratch.Solution;
        Array.Clear(coarseRhs);
        foreach(int i in nodes) coarseRhs[parent[i]]+=rhs[i]+Neighbours(i,solution)-solution[i]/inverse[i];
        coarse.Apply(coarseRhs,coarseSolution,scratch.Next);
        foreach(int i in nodes) solution[i]+=coarseSolution[parent[i]];
        for(int n=nodes.Length-1;n>=0;n--)
        {
            int i=nodes[n];
            solution[i]=(rhs[i]+Neighbours(i,solution))*inverse[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float Neighbours(int i,float[] v)
    {
        float n=0;
        if(i>0) n+=right[i-1]*v[i-1];
        if(i+1<v.Length) n+=right[i]*v[i+1];
        if(i>=width) n+=down[i-width]*v[i-width];
        if(i+width<v.Length) n+=down[i]*v[i+width];
        return n;
    }
}
