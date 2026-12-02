"""Exercise all five acceptance checks on the cached audit image."""
from replay import *

def quantiles(values):
    return {k:float(v) for k,v in zip(('min','p05','median','p95','max'),np.percentile(values,[0,5,50,95,100]))}

def comparisons(s):
    fixed=encode(s['result'])
    frames=[s['rgb'],read(REF/'bridge-fixed.png'),fixed]
    labels=['Original','Previous','MD']
    def board(filename, boxes, w, h):
        sheet=np.full((36+(h+9)*len(boxes),3*(w+6)+6,3),249,np.uint8)
        for col,label in enumerate(labels):
            x=6+col*(w+6)
            cv2.putText(sheet,label,(x,25),cv2.FONT_HERSHEY_SIMPLEX,.65,(35,35,35),1,cv2.LINE_AA)
            for row,(l,t,r,b) in enumerate(boxes):
                tile=frames[col][t:b,l:r]; scale=min(w/tile.shape[1],h/tile.shape[0])
                tile=cv2.resize(tile,(round(tile.shape[1]*scale),round(tile.shape[0]*scale)),interpolation=cv2.INTER_CUBIC)
                top=36+row*(h+9)+(h-tile.shape[0])//2
                left=x+(w-tile.shape[1])//2
                sheet[top:top+tile.shape[0],left:left+tile.shape[1]]=tile
        Image.fromarray(sheet).save(OUT/filename,quality=96,subsampling=0)
    board('detail.jpg',[(460,477,637,573),(505,384,640,480),(36,153,162,237)],320,180)
    board('full.jpg',[(0,0,640,960)],274,411)

def checks():
    s=render()
    y,x=np.indices(s['a'].shape)
    a,m,z=s['a'],s['m'],s['zbg']
    frame=encode(s['result'])
    blue=frame[...,2].astype('i2')-frame[...,0].astype('i2')
    roi=(x>=460)&(x<=535)&(y>=490)&(y<=570)&(m==0)
    visible=roi&(a<.05)&(s['prob']<.5)
    def lower(roi):
        return dict(pixels=int(roi.sum()),depth_m=quantiles(z[roi]),below95=int(np.sum(z[roi]<95)))
    low={'all_m0':lower(roi),'visible_non_sky':lower(visible),'raw_background_seeds_m':quantiles(s['raw'][visible&s['valid_bg']])}
    edge=(m>.1)&(m<.9)
    upper=edge&s['region']&(y<485)
    def edge_stats(area):
        return dict(count=int(area.sum()),blue_minus_red=quantiles(blue[area]),above6=int((blue[area]>6).sum()))
    gaps=[frame[py,px].tolist() for key,(px,py) in PROBES.items() if key.startswith('gap')]
    consistent=bool(np.all(z[m>.05]>=s['zm'][m>.05]) and np.all(z[a>.05]>=s['zn'][a>.05]))
    # On the diagonal wire choose the darkest source pixel per column relative to
    # its adjacent sky. Use the source only for selecting the sample coordinates.
    xx=np.arange(2,276)
    original_gray=cv2.cvtColor(s['rgb'],cv2.COLOR_RGB2GRAY).astype(float)
    yy0=np.rint(133+.68*xx).astype(int)
    candidates=yy0[None,:]+np.arange(-6,7)[:,None]
    yy=candidates[original_gray[candidates,xx].argmin(0),np.arange(len(xx))]
    original_contrast=(original_gray[yy-8,xx]+original_gray[yy+8,xx])/2-original_gray[yy,xx]
    xx,yy=xx[original_contrast>15],yy[original_contrast>15]
    gray=cv2.cvtColor(frame,cv2.COLOR_RGB2GRAY).astype(float)
    contrast=(gray[yy-8,xx]+gray[yy+8,xx])/2-gray[yy,xx]
    wire=dict(sampled_columns=len(xx),cols_with_contrast_over_5=int((contrast>5).sum()),contrast_srgb8=quantiles(contrast),
              assigned_near=int((s['thin'][yy,xx]&(s['dn'][yy,xx]<=s['dm'][yy,xx])).sum()),
              assigned_middle=int((s['thin'][yy,xx]&(s['dn'][yy,xx]>s['dm'][yy,xx])).sum()))
    guide=s['rgb'][390:454,500:596].astype('f')/255
    src=s['prob'][390:454,500:596]
    native=guided_filter(guide,src,4,.001)
    fallback=guided_filter(guide,src,4,.001,fallback=True)
    difference=np.abs(native-fallback)
    flat_guide=np.zeros_like(guide)
    flat_filtered=guided_filter(flat_guide,src,4,.001,fallback=True)
    once=cv2.boxFilter(src,-1,(9,9),borderType=cv2.BORDER_REFLECT)
    expected=cv2.boxFilter(once,-1,(9,9),borderType=cv2.BORDER_REFLECT)
    assert np.isfinite(fallback).all() and np.allclose(flat_filtered,expected,atol=1e-6)
    # No transfer of red from a perfectly focused near object onto a blue background.
    c=np.zeros((49,65,3),np.float32);c[...,2]=1;c[10:39,22:43]=[1,0,0]
    depth=np.full(c.shape[:2],1000.);depth[10:39,22:43]=10
    depth[:2]=np.inf;depth[-2:]=np.nan
    blurred=apply_depth_blur(c,depth,10,100,12)
    far=~(depth==10)
    assert np.isfinite(blurred).all() and np.abs(blurred[far,0]).max()<1e-4
    assert np.max(np.abs(blurred[~far]-c[~far]))<1e-4
    assert np.array_equal(apply_depth_blur(c,depth,10,0),c)
    dmap=np.where(s['an']>=.5,s['zn'],np.where(s['am']>=.5,s['zm'],np.where(s['sky']>=.5,np.inf,z)))
    focus=float(np.median(s['zn'][a==1]))
    dof=apply_depth_blur(s['c'],dmap,focus,100,12)
    Image.fromarray(encode(dof)).save(OUT/'bridge-dof.png')
    comparisons(s)
    report=dict(lower_arch=low,occlusion_order_holds=consistent,sky_gaps=gaps,upper_edges=edge_stats(upper),
                all_partial_steel=edge_stats(edge),steel_depth_m=quantiles(s['zm'][m==1]),
                tram_depth_m=quantiles(s['zn'][a==1]),wire=wire,
                horizontal_step='Inspect detail.jpg at y=500..515. There is no skyline row/column cutoff in the renderer.',
                guided_fallback_max_diff=float(difference.max()),dof_test_far_red=float(blurred[far,0].max()),
                dof_example=dict(focus_m=focus,aperture_k=100,max_coc_px=12))
    (OUT/'acceptance.json').write_text(json.dumps(report,indent=2))
    print(json.dumps(report,indent=2))

if __name__=='__main__':
    checks()
