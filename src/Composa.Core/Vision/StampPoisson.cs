using System.Runtime.CompilerServices;
namespace Composa.Vision;

/// <summary>Integrates measured edge increments in least squares over a connected grid.
/// The anchor fixes translation. A shared multigrid hierarchy preconditions all three solves.</summary>
internal sealed class StampPoisson
{
    private readonly int width;
    private readonly byte[] edges;
    private readonly float[] diagonal;
    private readonly StampMultigrid preconditioner;
    private readonly int[] nodes;

    public StampPoisson(int width, byte[] edges, int anchor)
    {
        this.width=width;
        this.edges=edges;
        nodes=Enumerable.Range(0,edges.Length).Where(i=>edges[i]!=0 && i!=anchor).ToArray();
        diagonal=new float[edges.Length];
        preconditioner=StampMultigrid.Create(width,edges,anchor);
        foreach(int i in nodes) diagonal[i]=System.Numerics.BitOperations.PopCount((uint)edges[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float[] Integrate(float[] right,float[] down, ReadOnlySpan<int> traversal)
    {
        var solution=new float[edges.Length];
        var residual=new float[edges.Length];
        var direction=new float[edges.Length];
        var work=new float[edges.Length];
        // A tree integral already reproduces every integrable gradient. Solve only
        // its cycle error, retaining exactly the same full-grid least-squares target.
        var visited = new bool[edges.Length];
        visited[traversal[0]] = true;
        foreach (int i in traversal[1..])
        {
            int e = edges[i];
            if ((e & 1) != 0 && visited[i-1]) solution[i] = solution[i-1] + right[i-1];
            else if ((e & 2) != 0 && visited[i+1]) solution[i] = solution[i+1] - right[i];
            else if ((e & 4) != 0 && visited[i-width]) solution[i] = solution[i-width] + down[i-width];
            else solution[i] = solution[i+width] - down[i];
            visited[i] = true;
        }
        double norm=0, rhsNorm=0;
        foreach(int i in nodes)
        {
            int e=edges[i];
            float b=((e&1)!=0?right[i-1]:0)-right[i]+((e&4)!=0?down[i-width]:0)-down[i];
            rhsNorm+=(double)b*b;
            float value = solution[i];
            if ((e & 1) != 0) b -= value - solution[i-1];
            if ((e & 2) != 0) b -= value - solution[i+1];
            if ((e & 4) != 0) b -= value - solution[i-width];
            if ((e & 8) != 0) b -= value - solution[i+width];
            residual[i]=b;
            norm+=(double)b*b;
        }
        if(norm<=Math.Max(1e-20, rhsNorm*1e-10)) return solution;
        var scratch = preconditioner.AllocateScratch();
        double initial=rhsNorm,last=0;
        for(int pass=0;pass<Math.Max(120,Math.Min(800,width+edges.Length/width));pass++)
        {
            preconditioner.Apply(residual,work,scratch);
            double rho=0;
            foreach(int i in nodes) rho+=(double)work[i]*residual[i];
            if (!(rho>0)) break;
            float beta=pass==0?0:(float)(rho/last);
            foreach(int i in nodes) direction[i]=work[i]+beta*direction[i];
            double denominator=0;
            foreach(int i in nodes)
            {
                int e=edges[i];
                float v=diagonal[i]*direction[i];
                if((e&1)!=0) v-=direction[i-1];
                if((e&2)!=0) v-=direction[i+1];
                if((e&4)!=0) v-=direction[i-width];
                if((e&8)!=0) v-=direction[i+width];
                work[i]=v;
                denominator+=(double)v*direction[i];
            }
            if(!(denominator>0)) break;
            float alpha=(float)(rho/denominator);
            norm=0;
            foreach(int i in nodes)
            {
                solution[i]+=alpha*direction[i];
                residual[i]-=alpha*work[i];
                norm+=(double)residual[i]*residual[i];
            }
            if(norm<=initial*1e-10) break;
            last=rho;
        }
        return solution;
    }
}

