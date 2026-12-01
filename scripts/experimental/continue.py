"""Independent RGB alpha plus camera-depth/color continuation, packed for depth.16 Core."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path
import struct
from time import perf_counter

import cv2
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent
CASES = json.loads((ROOT/"cases.json").read_text(encoding="utf8"))
FAR, SKY, MISSING = 4093, 4094, 4095
WRITE_DIAGNOSTICS = True

def smooth(a,b,x):
    t = np.clip((x-a)/(b-a),0,1)
    return t*t*(3-2*t)

def read_coverage(path):
    contents = path.read_bytes()
    magic,w,h = struct.unpack_from("<4sii",contents)
    assert magic == b"DVC3"
    primary, optical = np.frombuffer(contents,"<u4",w*h*2,12).reshape(2,h,w)
    return w,h,primary,optical

def write_coverage(path,primary,optical):
    h,w=primary.shape
    with path.open("wb") as f:
        f.write(struct.pack("<4sii",b"DVC3",w,h))
        primary.astype("<u4",copy=False).tofile(f)
        optical.astype("<u4",copy=False).tofile(f)

def show(path,array):
    Image.fromarray(np.uint8(np.clip(np.round(array*255),0,255))).save(path)

def sample_continuation(seed):
    if not np.any(seed):
        return np.full(seed.shape,np.inf,np.float32),None
    distance, labels = cv2.distanceTransformWithLabels((~seed).astype(np.uint8),cv2.DIST_L2,5,labelType=cv2.DIST_LABEL_PIXEL)
    lookup = np.zeros(labels.max()+1,np.int32)
    lookup[labels[seed]] = np.flatnonzero(seed)
    return distance,lookup[labels]

def gaussian(array, sigma):
    return cv2.GaussianBlur(array,(0,0),sigma,borderType=cv2.BORDER_REFLECT_101)

def decode(value):
    return np.where(value<=.04045,value/12.92,((value+.055)/1.055)**2.4)
def encode(value):
    value=np.clip(value,0,1)
    return np.where(value<=.0031308,value*12.92,1.055*np.power(value,1/2.4)-.055)

def nearest_camera(path, w,h):
    data=path.read_bytes()
    mw,mh,focal,near,far=struct.unpack_from("<iifff",data)
    z=np.frombuffer(data,"<f4",mw*mh,20).reshape(mh,mw)
    good=(z>0)&np.isfinite(z)
    numerator=cv2.resize(np.where(good,z,0).astype(np.float32),(w,h),interpolation=cv2.INTER_LINEAR)
    mass=cv2.resize(good.astype(np.float32),(w,h),interpolation=cv2.INTER_LINEAR)
    metric=numerator/np.maximum(.00001,mass)
    norm=np.clip((metric-near)/max(.00001,far-near),0,1)
    return norm,metric, mass>.995, max(w/mw,h/mh)

def rgba_color(color):
    b8=np.uint32(np.round(np.clip(encode(color),0,1)*255))
    return np.maximum(1,(b8[...,0]<<16)|(b8[...,1]<<8)|b8[...,2])

def box_mean(array, radius):
    size = 2 * radius + 1
    return cv2.boxFilter(array, -1, (size, size), borderType=cv2.BORDER_REFLECT_101)

def interior_minima(alpha):
    # A plateau in a small gap is a valid minimum. Contrast against the wider
    # neighborhood excludes the entire unsegmented image.
    small = cv2.erode(alpha, _ELLIPSE_3)
    outer = cv2.dilate(alpha, _ELLIPSE_7)
    return (alpha <= small + .025) & (outer > alpha + .065)

_ELLIPSE_3 = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (3, 3))
_ELLIPSE_7 = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (7, 7))
_ELLIPSE_15 = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (15, 15))

def unmix_foreground(image, alpha, background, foreground_prior):
    a = alpha[..., None]
    reg = .04 * (1 - a)**2 + 1e-4
    foreground = (a * (image - (1 - a) * background) + reg * foreground_prior) / (a*a + reg)
    return np.clip(np.where(a >= 1, image, foreground), 0, 1)

def previous_pair(primary, front_depth, back_depth, front_alpha):
    near = primary & MISSING
    far = (primary >> 12) & MISSING
    single = (far == MISSING) | (near == far)
    near32, far32 = near.astype(np.int32), far.astype(np.int32)
    match_far = (np.abs(near32 - back_depth) < np.abs(near32 - front_depth)) | (near == SKY)
    # An existing one-layer pixel has the same response under either
    # equivalent two-layer representation, including classified sky.
    previous_alpha = np.where(single, ~match_far, front_alpha).astype(np.float32)
    near32 = np.where(single & match_far, front_depth, near32)
    far32 = np.where(single, np.where(match_far, near, back_depth), far32)
    return near32, far32, previous_alpha

def join_depth(before, after, weight):
    # 4094 and 4095 are enum values. Interpolating into/from them as metric
    # depths invents foreground. Keep the finite side of a transition finite.
    before_sky, after_sky = before == SKY, after == SKY
    before_finite, after_finite = before <= FAR, after <= FAR
    numeric = np.round(before * (1-weight) + after * weight)
    categorical = np.where(before_sky == after_sky, np.where(weight >= .5, after, before),
                           np.where(weight >= .9, after, before))
    return np.where(before_finite & after_finite, numeric, categorical).astype(np.uint32)

def signed_color_supported():
    import os
    return os.environ.get("COMPOSA_LAB_SIGNED_SKY") == "1"

def grid(value, size):
    return cv2.resize(value, size, interpolation=cv2.INTER_AREA)

def point_sample(plane, y, x, shape):
    h, w = shape
    sy = np.clip((y.astype(np.float32) + .5) * (plane.shape[0] / h) - .5, 0, plane.shape[0] - 1)
    sx = np.clip((x.astype(np.float32) + .5) * (plane.shape[1] / w) - .5, 0, plane.shape[1] - 1)
    iy, ix = sy.astype(np.int32), sx.astype(np.int32)
    ny = np.minimum(iy + 1, plane.shape[0] - 1)
    nx = np.minimum(ix + 1, plane.shape[1] - 1)
    u, v = (sx-ix).astype(np.float32), (sy-iy).astype(np.float32)
    if plane.ndim == 3:
        u, v = u[:, None], v[:, None]
    return (plane[iy,ix]*(1-u)+plane[iy,nx]*u)*(1-v)+(plane[ny,ix]*(1-u)+plane[ny,nx]*u)*v

def guide_luma(rgb):
    return np.sqrt(np.maximum(0, rgb[...,0]*.22+rgb[...,1]*.68+rgb[...,2]*.10))

def guided_coefficients(values, mass, guide, radii):
    """Weighted local regression coefficients on the analysis grid."""
    m = mass[...,None]
    g = guide[...,None]
    moments = np.concatenate((m, m*g, m*g*g, m*values, m*g*values),axis=2)
    count = values.shape[2]
    a = np.zeros_like(values)
    b = np.zeros_like(values)
    kernel_mass = np.zeros_like(mass)
    for i, radius in enumerate(dict.fromkeys(radii)):
        s = box_mean(moments,radius)
        density = s[...,0]
        denominator = np.maximum(1e-7,density)[...,None]
        mu = s[...,1:2]/denominator
        vmean = s[...,3:3+count]/denominator
        variance = np.maximum(s[...,2:3]/denominator-mu**2,0)
        coefficient = (s[...,3+count:]/denominator-mu*vmean)/(variance+.002)
        coefficient = np.clip(coefficient,-.55,.55)
        weight = (.49**i) * smooth(.00018,.092,density)
        a += coefficient*weight[...,None]
        b += (vmean-coefficient*mu)*weight[...,None]
        kernel_mass += weight
    # Smooth the regression coefficients themselves on the analysis grid.
    combined = box_mean(np.concatenate((a,b,kernel_mass[...,None]),axis=2),1)
    return combined

def sampled_fit(seed, anchor_depth, low_rgb, guide_low, size, ratios, y, x, full_rgb, shape,
                sky=None, extra=None):
    weight = grid(seed.astype(np.float32),size)
    pure = (weight > .74)
    mass = np.where(pure,weight,0)
    d = grid(anchor_depth * seed,size) / np.maximum(weight,1e-7)
    values = np.concatenate((low_rgb,d[...,None]),axis=2).astype(np.float32)
    if sky is not None:
        sky_mass = grid((sky & seed).astype(np.float32),size)/np.maximum(weight,1e-7)
        values = np.concatenate((values,sky_mass[...,None]),axis=2)
    if extra is not None:
        gap, gap_depth, gap_sky = extra
        local_density = grid(gap.astype(np.float32),size)
        local_depth = grid(gap_depth*gap,size)/np.maximum(local_density,1e-7)
        local_sky = grid((gap_sky & gap).astype(np.float32),size)/np.maximum(local_density,1e-7)
        # Interior negative space contributes depth. Its mixed RGB never
        # becomes a seed: take the closest coherent background guide color.
        _, pure_lookup = sample_continuation(pure)
        added = (~pure)&(local_density>.045)
        if pure_lookup is not None and np.any(added):
            coords = pure_lookup[added]
            values[added,:3] = low_rgb.reshape(-1,3)[coords]
            values[added,3] = local_depth[added]
            values[added,4] = local_sky[added]
            mass[added] = .48*local_density[added]
    if not np.any(mass):
        mass = weight
    rays = guided_coefficients(values,mass,guide_low,ratios)
    model = point_sample(rays,y,x,shape)
    channels = values.shape[2]
    support = model[:,-1]
    reference = guide_luma(full_rgb)[:,None]
    result = (model[:,:channels]*reference+model[:,channels:2*channels])/np.maximum(1e-7,support[:,None])
    weak = support < .0005
    if np.any(weak):
        _, nearest = sample_continuation(mass>.0001)
        if nearest is None:
            return None, support
        h,w=shape
        gy = np.minimum((y[weak]*size[1])//h,size[1]-1)
        gx = np.minimum((x[weak]*size[0])//w,size[0]-1)
        extra_values = values.reshape(-1,channels)[nearest[gy,gx]]
        blend = smooth(0,.0005,support[weak])[:,None]
        result[weak] = np.clip(result[weak],0,1)*blend + extra_values*(1-blend)
    return np.clip(result,0,1), support

def depth_planes(primary):
    return (primary & MISSING).astype(np.uint16), ((primary >> 12) & MISSING).astype(np.uint16)


def pack_matte(front, back, coverage, background):
    """Pack pure classes as singles, with one physical coverage for both DVC3 lanes."""
    mixed = (coverage > .02) & (coverage < .98)
    z0 = np.where(coverage <= .02, back, front).astype(np.uint32)
    z1 = np.where(mixed, back, MISSING).astype(np.uint32)
    opacity = np.where(mixed, np.rint(coverage * 255), 255).astype(np.uint32)
    keep_color = mixed & ((back <= FAR) | ((back == SKY) & signed_color_supported()))
    color = np.where(keep_color, rgba_color(background), 0).astype(np.uint32)
    return z0 | (z1 << 12) | (opacity << 24), color | (opacity << 24)


def rgb_distance(a, b):
    return np.sqrt(np.mean((a - b)**2, axis=-1))


def store_pure_background(p, q, solid, depth, image):
    color = np.rint(encode(image[solid])*255).astype(np.uint32)
    z = np.broadcast_to(depth, p.shape)[solid].astype(np.uint32)
    p[solid] = z | (MISSING << 12) | (255 << 24)
    q[solid] = (255 << 24) | (color[:,0] << 16) | (color[:,1] << 8) | color[:,2]


def rgb_matte(image, front, back):
    direction = front - back
    energy = np.sum(direction**2, axis=-1)
    opacity = np.clip(np.sum((image-back)*direction, axis=-1) / np.maximum(1e-6, energy), 0, 1)
    error = rgb_distance(image, back + opacity[..., None]*direction)
    return opacity, error, energy


def guided_rgb(guide, values, radius=4, epsilon=1e-4):
    """Full-resolution RGB guided filter, with an analytic 3x3 symmetric solve."""
    mean = box_mean(guide, radius)
    mean_p = box_mean(values, radius)
    cov = box_mean(guide*values[..., None], radius) - mean*mean_p[..., None]
    r, g, b = np.moveaxis(guide, -1, 0)
    mr, mg, mb = np.moveaxis(mean, -1, 0)
    a = np.maximum(0, box_mean(r*r, radius)-mr*mr) + epsilon
    d = np.maximum(0, box_mean(g*g, radius)-mg*mg) + epsilon
    f = np.maximum(0, box_mean(b*b, radius)-mb*mb) + epsilon
    b = box_mean(r*g, radius)-mr*mg
    c = box_mean(r*guide[..., 2], radius)-mr*mb
    e = box_mean(g*guide[..., 2], radius)-mg*mb
    adj = (d*f-e*e, c*e-b*f, b*e-c*d, a*f-c*c, b*c-a*e, a*d-b*b)
    aa, ab, ac, ad, ae, af = adj
    determinant = np.maximum(epsilon**3*.8, a*aa+b*ab+c*ac)
    u, v, w = np.moveaxis(cov, -1, 0)
    coefficients = np.stack((aa*u+ab*v+ac*w, ab*u+ad*v+ae*w, ac*u+ae*v+af*w), axis=-1)
    coefficients /= determinant[..., None]
    bias = mean_p - np.sum(coefficients*mean, axis=-1)
    return np.clip(np.sum(box_mean(coefficients, radius)*guide, axis=-1)+box_mean(bias, radius), 0, 1)


def sky_matte(near, far, rgb):
    coarse = (near == SKY) | (far == SKY)
    radius = int(np.clip(round(max(near.shape)*.014), 14, 20))
    if not coarse.any() or coarse.all():
        return None
    ds, _ = sample_continuation(coarse)
    dl, _ = sample_continuation(~coarse)
    sure_sky = dl > radius
    sure_land = (ds > radius) & (near <= FAR)
    if not sure_sky.any() or not sure_land.any():
        return None

    # Reject isolated seed colors within the eroded sky without imposing a blue hue.
    weight = sure_sky.astype(np.float32)
    mass = box_mean(weight, radius)
    mean = box_mean(rgb*weight[..., None], radius)/np.maximum(.001, mass[..., None])
    variance = box_mean(rgb**2*weight[..., None], radius)/np.maximum(.001, mass[..., None]) - mean**2
    score = np.mean((rgb-mean)**2/(np.maximum(0, variance)+.00035), axis=-1)
    sure_sky &= score < 4.5
    _, sky_lookup = sample_continuation(sure_sky)
    if sky_lookup is None:
        return None
    sky_ref = rgb.reshape(-1, 3)[sky_lookup]
    sky_dist = rgb_distance(rgb, sky_ref)

    # Follow matching sky color through the openings of thin structures. Bridge
    # across the deck or lattice, but require continuity to eroded sky or a
    # missing camera sample so similarly colored finite water stays finite.
    chroma = rgb / np.maximum(.06, rgb.sum(axis=2, keepdims=True))
    reference_chroma = chroma.reshape(-1, 3)[sky_lookup]
    chroma_error = rgb_distance(chroma, reference_chroma)
    matches = (sky_dist < .076) | ((sky_dist < .155) & (chroma_error < .027))
    reach = max(radius*4, round(max(near.shape)*.15))
    connected_input = matches & (ds <= reach)
    across_structure = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (23, 23))
    connected_input = cv2.dilate((connected_input | sure_sky).astype(np.uint8), across_structure)
    _, labels = cv2.connectedComponents(connected_input)
    supported = np.zeros(labels.max()+1, bool)
    supported[labels[sure_sky]] = True
    connected = supported[labels]
    band = (ds <= radius) & (dl <= radius)
    strong_sky = connected & ((sky_dist <= .048) | ((chroma_error <= .023) & (sky_dist <= .145)))
    strong_sky |= (near == MISSING) & matches & (sky_dist <= .086) & (ds <= reach)
    promoted = ~coarse & strong_sky
    band |= promoted | (coarse & (dl <= radius*2) & (sky_dist > .105))
    band |= cv2.dilate(promoted.astype(np.uint8), _ELLIPSE_7).astype(bool)
    if promoted.any():
        promoted_dist, _ = sample_continuation(promoted)
        band |= (near == MISSING) & (far == MISSING) & (promoted_dist <= radius) & (ds <= reach)
    land_seed = (near <= FAR) & ~strong_sky & (sky_dist >= .084) & ((~coarse) | (dl <= radius))
    land_seed |= sure_land & ~strong_sky & (sky_dist > .042)
    _, land_lookup = sample_continuation(land_seed)
    if land_lookup is None:
        return None
    # A partially mixed nearest land pixel would force opaque coverage. Use a
    # second, more distinctive local color when it lies within a few pixels.
    strong_land = land_seed & (sky_dist >= .14)
    strong_land_dist, strong_land_lookup = sample_continuation(strong_land)
    if strong_land_lookup is not None:
        land_lookup = np.where(strong_land_dist <= 5, strong_land_lookup, land_lookup)
    y, x = np.nonzero(band)
    sky_support_dist, local_sky = sample_continuation(strong_sky | sure_sky)
    sky_index = np.where(sky_support_dist[y, x] <= radius, local_sky[y, x], sky_lookup[y, x])
    I, B = rgb[y, x], rgb.reshape(-1, 3)[sky_index]
    land_index = land_lookup[y, x]
    F = rgb.reshape(-1, 3)[land_index]
    fg, error, energy = rgb_matte(I, F, B)
    land_dist = rgb_distance(I, F)
    sky_error = sky_dist[y, x]
    # Off the color line, choose by color affinity. The coarse class is only
    # a tie breaker when the two seed populations are indistinguishable.
    affinity = smooth(-.043, .043, sky_error-land_dist)
    explainable = smooth(.004, .020, energy)*(1-smooth(.025, .095, error))
    fg = fg*explainable + affinity*(1-explainable)
    fg = np.where((sky_error > .105) & (error > .062), 1, fg)
    fg = np.where(strong_sky[y, x], 0, fg)
    prior = (~coarse).astype(np.float32)
    prior[y, x] = fg
    refined = guided_rgb(rgb, prior)[y, x]
    fg = np.where(strong_sky[y, x], 0, fg*.80 + refined*.20)
    fg = np.where((fg < .08) & (sky_error < .043), 0, fg)
    fg = np.where((fg > .94) & (land_dist < .045), 1, fg)
    fg = np.where(~coarse[y, x] & ~connected[y, x] & ~strong_sky[y, x], 1, fg)
    land_depth = near.ravel()[land_index]
    # Preserve depth on land that already has a trusted finite front surface.
    keep = (near[y, x] <= FAR) & (fg >= .98) & (far[y, x] != SKY)
    land_depth = np.where(keep, near[y, x], land_depth)
    active = ~(keep & ~coarse[y, x])
    y, x, fg, land_depth, B = (v[active] for v in (y, x, fg, land_depth, B))
    B = np.minimum(B, rgb[y, x]/np.maximum(1-fg[:, None], .001))
    packed = pack_matte(land_depth, np.full(len(y), SKY), fg, B)
    return y, x, *packed, B, np.ones_like(fg)


def flying_matte(near, far, rgb):
    z = near.astype(np.float32)
    finite = (near <= FAR) & (far != SKY)
    k9, k17 = np.ones((9, 9), np.uint8), np.ones((17, 17), np.uint8)
    lo, hi = cv2.erode(z, k17), cv2.dilate(z, k17)
    variation = cv2.dilate(z, k9)-cv2.erode(z, k9)
    stable = finite & (variation < 110)
    ramp = finite & (hi <= FAR) & ((hi-lo) >= 155) & ~stable
    y, x = np.nonzero(ramp)
    if not len(y):
        return None
    axis = gaussian(z, 3.0)
    gy = cv2.Sobel(axis, -1, 0, 1)[y, x]
    gx = cv2.Sobel(axis, -1, 1, 0)[y, x]
    magnitude = np.maximum(.01, np.hypot(gx, gy))
    dy, dx = gy/magnitude, gx/magnitude
    h, w = z.shape

    def endpoint(sign):
        best = np.full(len(y), np.inf, np.float32)
        index = y*w+x
        for reach in (8, 12, 17, 23):
            yy = np.clip(y + np.rint(sign*reach*dy).astype(np.intp), 0, h-1)
            xx = np.clip(x + np.rint(sign*reach*dx).astype(np.intp), 0, w-1)
            score = np.where(stable[yy, xx] & (sign*(z[yy, xx]-z[y, x]) >= 18), reach, np.inf)
            improve = score < best
            index[improve] = (yy*w+xx)[improve]
            best = np.minimum(best, score)
        return index

    i, j = endpoint(-1), endpoint(1)
    front, back = near.ravel()[i], near.ravel()[j]
    F, B = rgb.reshape(-1, 3)[i], rgb.reshape(-1, 3)[j]
    fg, error, energy = rgb_matte(rgb[y, x], F, B)
    gap = back.astype(np.int32)-front
    flat = np.maximum(variation.ravel()[i], variation.ravel()[j])
    accepted = (gap >= 200) & (flat < 12+gap*.055) & (energy >= .016) & (error < .041)
    if not accepted.any():
        return None
    y, x, dx, dy, F, B, fg, front, back = (a[accepted] for a in (y, x, dx, dy, F, B, fg, front, back))
    smoothed = gaussian(rgb, .8)

    def at(offset):
        yy = np.clip(y+np.rint(offset*dy).astype(np.intp), 0, h-1)
        xx = np.clip(x+np.rint(offset*dx).astype(np.intp), 0, w-1)
        return smoothed[yy, xx]

    # Locate a directed RGB crossing inside the ramp. Color changes that run
    # along the depth discontinuity or oscillate within a texture fail the fit.
    relation = np.zeros(len(y), bool)
    crossing = np.full(len(y), np.inf, np.float32)
    for offset in range(-9, 10, 3):
        p0, e0, _ = rgb_matte(at(offset-2), F, B)
        p1, e1, _ = rgb_matte(at(offset+2), F, B)
        matched = (p0 >= .70) & (p1 <= .30) & (e0 < .043) & (e1 < .043)
        relation |= matched
        crossing = np.where(matched, np.minimum(crossing, abs(offset)), crossing)
    support = np.zeros(z.shape, np.float32)
    support[y, x] = relation
    strength = smooth(.20, .78, box_mean(support, 3)[y, x])
    accepted = relation & (strength > .025)
    if not accepted.any():
        return None
    y, x, B, fg, front, back, crossing, strength = (a[accepted] for a in (y, x, B, fg, front, back, crossing, strength))
    fg = smooth(.10, .90, fg)
    # A mixed sample must be supported by a local RGB transition. Flat pixels
    # throughout the ramp receive the matching plateau, with no depth blending.
    foreground = np.where(crossing <= 3, fg, (fg >= .5).astype(np.float32))
    edge = (crossing <= 3) & (foreground > .02) & (foreground < .98)
    if edge.any():
        # Local RGB trimap with fixed plateau samples and only the genuinely
        # mixed crossing allowed to change. Independent objects share this pass.
        anchors = np.zeros(z.shape, bool)
        anchors[y,x] = True
        _, lookup = sample_continuation(anchors)
        matte = np.zeros(z.shape, np.float32)
        matte[y,x] = foreground
        extrapolated = matte.ravel()[lookup]
        y0,y1 = max(0,y.min()-8),min(h,y.max()+9)
        x0,x1 = max(0,x.min()-8),min(w,x.max()+9)
        area = np.s_[y0:y1,x0:x1]
        guided = guided_rgb(rgb[area], extrapolated[area], radius=3)[y[edge]-y0,x[edge]-x0]
        foreground[edge] = .8*foreground[edge]+.2*guided
    B = np.minimum(B, rgb[y,x]/np.maximum(1-foreground[:,None], .001))
    before = z[y, x]
    front = np.rint(before + strength*(front-before))
    back = np.rint(before + strength*(back-before))
    p, q = pack_matte(front, back, foreground, B)
    store_pure_background(p, q, foreground <= .02, back, rgb[y,x])
    return y, x, p, q, B, strength


def sparse_lowpass(shape, y, x, correction, alpha):
    """Spread only far-color residuals, with a bounded spatial bandwidth."""
    a = alpha[:,None]
    w = (1 - a)**2
    sparse = np.zeros((*shape,4),np.float32)
    sparse[y,x,:3] = correction*w
    sparse[y,x,3] = 1
    pooled = box_mean(sparse,3)[y,x]
    low = pooled[:,:3]/np.maximum(.0001,pooled[:,3:])
    return np.where(a>.25,low,correction*w)

def pack_pair(p, q, f, b, a, color, g):
    fn,bn,ra = previous_pair(p,f,b,(p>>24).astype(np.float32)/255)
    _,_,sa = previous_pair(p,f,b,(q>>24).astype(np.float32)/255)
    zf,zb = join_depth(fn,f,g),join_depth(bn,b,g)
    direction = (b>f+6)&(zb>=zf)
    g = np.where(direction,g,0)
    raw = np.round((ra*(1-g)+a*g)*255).astype(np.uint32)
    soft = np.round((sa*(1-g)+a*g)*255).astype(np.uint32)
    prev = q&0xffffff
    prior_color = unpack_color(q)
    prior_color = np.where((prev!=0)[:,None],prior_color,color)
    col = rgba_color(prior_color*(1-g[:,None])+color*g[:,None])
    signed_sky = (zb==SKY) & (zf<=FAR) & signed_color_supported()
    fractional = ((raw>0)|(soft>0)) & ((raw<255)|(soft<255))
    col = np.where(fractional & ((zb<=FAR)|signed_sky),col,0).astype(np.uint32)
    active = g>=.006
    return (np.where(active,zf|(zb<<12)|(raw<<24),p).astype(np.uint32),
            np.where(active,col|(soft<<24),q).astype(np.uint32))

def unpack_color(q):
    _code = np.stack(((q>>16)&255,(q>>8)&255,q&255),axis=-1)
    return SRGB_LINEAR[_code]

def response_luts():
    codes = np.arange(4096,dtype=np.float32)
    depth = np.minimum(codes/FAR,1)
    def fog(start,density):
        return np.where(codes<=FAR,1-np.exp(-density*np.maximum(0,depth-start)),0)
    return (fog(.08,4.90), fog(.12,1.05),
            np.where(codes<MISSING,smooth(.105-.032,.105,depth)*(1-smooth(.80,.80+.032,depth)),0))

SRGB_LINEAR = decode(np.arange(256,dtype=np.float32)/255)
RESPONSES = response_luts()
TINTS = SRGB_LINEAR[np.array([[181,201,223],[198,213,231]])]

def proxy_colors(p,q,linear,relative_y):
    near,far=p&MISSING,(p>>12)&MISSING
    a=(.14*(p>>24)+.86*(q>>24)).astype(np.float32)/255
    b=1-a
    packed_color=unpack_color(q)
    output=[]
    sky_ramp = smooth(0,.58,relative_y)
    for i,lut in enumerate(RESPONSES):
        fn,bn=lut[near],lut[far]
        if i<2:
            exposure=(4.9*(1-.08),1.05*(1-.12))[i]
            upper,lower=1-np.exp(-.10*exposure),1-np.exp(-.55*exposure)
            haze=upper+(lower-upper)*sky_ramp
            fn,bn=np.where(near==SKY,haze,fn),np.where(far==SKY,haze,bn)
        opacity=a*fn+b*bn
        if i<2:
            differential=(bn-fn)*b*smooth(0,.18,a)
            if not signed_color_supported():
                differential=np.maximum(0,differential)
            differential=np.where((q&0xffffff)!=0,differential,0)
            inherited=np.sign(differential[:,None])*np.minimum(linear,np.abs(differential[:,None])*packed_color)
            color=encode(linear*(1-opacity+differential)[:,None]+opacity[:,None]*TINTS[i]-inherited)
        else:
            srgb=encode(linear)
            exposed=np.round(encode(np.clip(linear * (2**1.3),0,1))*255)/255
            color=srgb+(exposed-srgb)*opacity[:,None]
        output.append(color)
    return np.stack(output,axis=1)

def bound_steps(primary,optical,y,x,packed,g,linear,original,relax,joint=False):
    """Suppress a new sharp render step on a locally smooth source patch."""
    if not len(y):
        return g
    p,q=primary[y,x],optical[y,x]
    source = linear[y,x]
    changed=(packed[0]!=p)|(packed[1]!=q)
    if not changed.any():
        return g
    if not changed.all():
        reduced=bound_steps(primary,optical,y[changed],x[changed],tuple(v[changed] for v in packed),
            g[changed],linear,original,np.asarray(relax)[changed] if np.ndim(relax) else relax,joint)
        result=g.copy()
        result[changed]=reduced
        return result
    h,w=primary.shape
    predicted = proxy_colors(*packed,source,(y+.5)/h)
    previous = proxy_colors(p,q,source,(y+.5)/h)
    attenuate=np.zeros(len(y),np.float32)
    flat=y*w+x if joint else None
    for dy,dx in ((1,0),(0,1),(-1,0),(0,-1)):
        iy,ix=np.clip(y+dy,0,h-1),np.clip(x+dx,0,w-1)
        smooth_input=np.max(np.abs(original[iy,ix]-original[y,x]),axis=1)<=5.02/255
        idx=np.flatnonzero(smooth_input)
        if idx.size==0:
            continue
        iy,ix=iy[idx],ix[idx]
        neighbor=proxy_colors(primary[iy,ix],optical[iy,ix],linear[iy,ix],(iy+.5)/h)
        delta=np.max(np.abs(predicted[idx]-neighbor),axis=2)
        baseline=np.max(np.abs(previous[idx]-neighbor),axis=2)
        excess=np.max(np.maximum(0,delta-np.maximum(baseline+1.2/255,10.9/255)),axis=1)
        attenuate[idx]=np.maximum(attenuate[idx],smooth(0,4/255,excess))
    return g*(1-attenuate*(1-relax))

def low_horizon_sky(primary, optical):
    """Treat sky seen through substantial structures as low atmospheric air."""
    near, far = depth_planes(primary)
    sky = (near == SKY) | (far == SKY)
    if not sky.any():
        return np.zeros_like(sky)
    alpha = (.14*(primary >> 24)+.86*(optical >> 24))/255
    solid = (near <= FAR) & ((alpha >= .86) | (far <= FAR))
    # A wire or a single antialiased sample is not an overhead deck. A
    # horizontal core and a distant finite surface below triangulate the gap.
    span = max(7, round(primary.shape[1]*.014)) | 1
    overhead = cv2.morphologyEx(solid.astype(np.uint8), cv2.MORPH_OPEN, np.ones((5, span), np.uint8)) > 0
    above = np.maximum.accumulate(overhead, axis=0)
    distant = solid & (near >= 2370)
    distant = cv2.morphologyEx(distant.astype(np.uint8), cv2.MORPH_OPEN, np.ones((5, 7), np.uint8))
    distant = cv2.dilate(distant, np.ones((1, span*2+1), np.uint8)).astype(bool)
    below = np.maximum.accumulate(distant[::-1], axis=0)[::-1]
    low = above & below & (np.arange(primary.shape[0])[:, None] >= .34*primary.shape[0])
    selected = low & sky
    if selected.any():
        dist, lookup = sample_continuation(selected & ((near == SKY) | (alpha < .18)))
        if lookup is not None:
            missing = (near == MISSING) & (far == MISSING)
            # These small holes can contain sky, distant rooftops or the
            # silhouette of the bridge. None should render unattenuated.
            selected |= low & missing & (dist <= max(10, span*2+3))
    return selected


def prepare_scene(primary,optical,linear):
    near, far = depth_planes(primary)
    p, q = primary.copy(), optical.copy()
    background = np.zeros_like(linear)
    confidence = np.zeros(primary.shape, np.float32)
    for correct in (flying_matte, sky_matte):
        result = correct(near, far, linear)
        if result is not None:
            y, x, p_new, q_new, color, strength = result
            p[y, x], q[y, x] = p_new, q_new
            background[y, x], confidence[y, x] = color, strength
    low = low_horizon_sky(p, q)
    n, f = depth_planes(p)
    behind = low & (n < SKY) & (f == SKY)
    p[behind] = (p[behind] & np.uint32(~(MISSING << 12) & 0xffffffff)) | (FAR << 12)
    single = low & (n >= SKY)
    if single.any():
        store_pure_background(p, q, single, FAR, linear)
    confidence[low] = 1
    y, x = np.nonzero((p != primary) | (q != optical))
    return y, x, p[y, x], q[y, x], background[y, x], confidence[y, x]


def unmasked_foreground(alpha, near, front, far_seed, rgb):
    """Find near surfaces that have their own visible, connected interior."""
    _, reference = sample_continuation(far_seed)
    if reference is None:
        return np.zeros_like(alpha, dtype=bool)
    guide = np.sqrt(np.maximum(0, box_mean(rgb, 2)))
    contrast = rgb_distance(guide, guide.reshape(-1, 3)[reference])
    local_far = near.ravel()[reference].astype(np.int32)
    z = near.astype(np.int32)
    possible = (alpha < .075) & (near <= FAR) & (z <= front.astype(np.int32)+420) & (local_far-z >= 420)
    independent = possible & (box_mean(contrast, 4) > .046)
    independent = cv2.morphologyEx(independent.astype(np.uint8), cv2.MORPH_CLOSE, _ELLIPSE_7).astype(bool) & possible
    _, labels, stats, _ = cv2.connectedComponentsWithStats(independent.astype(np.uint8), connectivity=8)
    thick = cv2.distanceTransform(independent.astype(np.uint8), cv2.DIST_L2, 5) >= 12.5
    solid = np.bincount(labels[thick & (contrast>.055)], minlength=len(stats)) >= 18
    rim = np.concatenate((labels[0], labels[-1], labels[:,0], labels[:,-1]))
    touches = np.bincount(rim, minlength=len(stats)) >= 12
    retained = solid | (touches & (stats[:,cv2.CC_STAT_AREA] >= 400))
    retained[0] = False
    marked = retained[labels]
    # Carry the protection through small color gaps in a border-connected
    # foreground surface, without including a separate halo at the same depth.
    geometry = cv2.morphologyEx(possible.astype(np.uint8), cv2.MORPH_OPEN, _ELLIPSE_7)
    _, components, regions, _ = cv2.connectedComponentsWithStats(geometry, connectivity=8)
    rim = np.concatenate((components[0], components[-1], components[:,0], components[:,-1]))
    boundary_support = np.bincount(rim, minlength=len(regions))
    votes = np.bincount(components[marked], minlength=len(regions))
    anchored = (boundary_support >= 18) & (votes >= np.maximum(80, .15*regions[:,cv2.CC_STAT_AREA]))
    anchored[0] = False
    to_marked = cv2.distanceTransform((~marked).astype(np.uint8), cv2.DIST_L2, 5)
    holes = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (29,29))
    filled = cv2.morphologyEx(marked.astype(np.uint8), cv2.MORPH_CLOSE, holes).astype(bool)
    supported = filled | (anchored[components] & (to_marked <= 40))
    return cv2.dilate(supported.astype(np.uint8), _ELLIPSE_7).astype(bool) & possible & (box_mean(contrast,2) > .014)


def exterior_halo(alpha, primary, optical, linear):
    near, far = depth_planes(primary)
    finite = near <= FAR
    core = cv2.erode((alpha >= .95).astype(np.uint8), _ELLIPSE_7).astype(bool) & finite
    core_distance, core_index = sample_continuation(core)
    if core_index is None:
        return None
    subject = alpha >= .50
    distance, _ = sample_continuation(subject)
    radius = max(96, int(max(alpha.shape)*.12))
    minimum, maximum = np.percentile(near[core], (5, 95))
    # Wide ramps are clear evidence of a halo only when the subject's depth
    # is consistent. A subject extending in depth can have real soft layers.
    coherent_core = 1-smooth(520,950,maximum-minimum)
    front = near.ravel()[core_index]
    z = near.astype(np.int32)
    # A far alpha-zero sample is usable even when the far background naturally
    # changes depth. Inner samples need both a separation and a stable plateau.
    k = np.ones((9, 9), np.uint8)
    stable = (cv2.dilate(near, k)-cv2.erode(near, k)) <= 180
    # SKY is reconstructed by sky_matte. RGB-only similarity is insufficient
    # to turn a finite surface into sky while repairing a subject halo.
    outer = (alpha <= .01) & (distance > radius) & finite
    if not outer.any():
        return None
    floor = np.percentile(near[outer], 58)
    inner = (alpha <= .01) & (distance > 7) & finite & stable
    inner &= (z > front.astype(np.int32)+min(740, max(360, (maximum-minimum)*.25)))
    inner &= z >= floor-260
    seed = outer | inner
    distant = seed & (z >= np.maximum(floor-160, front.astype(np.int32)+620))
    protected = unmasked_foreground(alpha, near, front, distant, linear)
    seed &= ~protected
    seed_distance, seed_index = sample_continuation(seed)
    if seed_index is None:
        return None
    candidate = (alpha < .99) & (distance <= radius) & (core_distance <= radius*1.25)
    candidate &= finite & (far != SKY) & (seed_distance <= radius*2) & ~protected
    exterior_distance = cv2.distanceTransform((alpha < .05).astype(np.uint8), cv2.DIST_L2, 5)
    reach_in_depth = 1200 + 1000*coherent_core*smooth(6,12,exterior_distance)
    candidate &= (alpha > .01) | (z <= np.maximum(front.astype(np.int32)+reach_in_depth, maximum+230))
    y, x = np.nonzero(candidate)
    if not len(y):
        return None
    h, w = alpha.shape
    I = linear[y, x]
    F = linear.reshape(-1, 3)[core_index[y, x]]
    fg_depth = front[y, x]
    original = z[y, x]
    a = alpha[y, x]
    old_alpha = (.14*(primary[y, x] >> 24)+.86*(optical[y, x] >> 24))/255
    old_back = far[y, x].astype(np.float32)
    before = np.where(old_back <= FAR, original*old_alpha + old_back*(1-old_alpha), original)
    # A background halo borrows the subject's depth. A real surface on the
    # camera side, or one that gets nearer outwards, cannot be that halo.
    core_flat = core_index[y, x]
    ray_y, ray_x = y-core_flat//w, x-core_flat%w
    length = np.maximum(1, np.hypot(ray_y, ray_x))

    def outward_sample(offset):
        yy = np.clip(y+np.rint(offset*ray_y/length).astype(np.intp), 0, h-1)
        xx = np.clip(x+np.rint(offset*ray_x/length).astype(np.intp), 0, w-1)
        foreground = near[yy, xx].astype(np.float32)
        background = far[yy, xx].astype(np.float32)
        coverage = (.14*(primary[yy, xx] >> 24)+.86*(optical[yy, xx] >> 24))/255
        return np.where(background <= FAR, foreground*coverage+background*(1-coverage), foreground)

    depth_order = smooth(-70, -28, before-fg_depth)
    outward_order = smooth(-68, -24, outward_sample(8)-outward_sample(-8))
    order = np.minimum(depth_order, outward_order)
    best = np.full(len(y), np.inf, np.float32)
    index = seed_index[y, x].copy()
    shift = max(24, radius//2)
    shifts = [(0, 0)] + [(dy*shift, dx*shift) for dy in (-1, 0, 1) for dx in (-1, 0, 1) if dy or dx]
    for shift_y, shift_x in shifts:
        s = seed_index[np.clip(y+shift_y, 0, h-1), np.clip(x+shift_x, 0, w-1)]
        B = linear.reshape(-1, 3)[s]
        bg_depth = near.ravel()[s].astype(np.int32)
        mix, residual, _ = rgb_matte(I, F, B)
        color_error = np.where(a < .05, rgb_distance(I, B), residual+.06*np.abs(mix-a))
        distance_y, distance_x = s//w-y, s%w-x
        separation = np.hypot(distance_y, distance_x)
        spatial = separation/radius
        outward = (distance_y*ray_y+distance_x*ray_x)/length
        score = color_error + .031*spatial
        # A match well to the side of the outward ray can belong to a
        # different surface, such as water beside a building's foundation.
        seed_ok = (bg_depth-original >= 170) & (bg_depth-fg_depth >= 285) & (spatial <= 2)
        score = np.where(seed_ok & (outward >= .40*separation-2), score, np.inf)
        better = score < best
        index[better] = s[better]
        best = np.minimum(best, score)
    back = near.ravel()[index]
    B = linear.reshape(-1, 3)[index]
    # A large replacement needs an actual deeper plateau along the outward
    # ray. Similar-looking pixels elsewhere cannot justify it on their own.
    radial_depth = before.copy()
    for step in (20, 44, 80, radius):
        probe = outward_sample(step)
        radial_depth = np.maximum(radial_depth, np.where(probe <= FAR, probe, before))
    required_rise = np.clip(.25*(back-before), 110, 520)
    order *= smooth(.45, 1, (radial_depth-before)/required_rise)
    bg_error, fg_error = rgb_distance(I, B), rgb_distance(I, F)
    projection, residual, energy = rgb_matte(I, F, B)
    confident = (best < .115) & (bg_error < .085) & ((bg_error < fg_error*.75+.006) | (bg_error < .025))
    fractional = (a >= .025) & (a <= .98) & (best < .112) & (residual < .072)
    fractional &= (np.abs(projection-a) < .32) | (energy < .009)
    # Confirm a broad exterior leak before changing the old two-layer matte.
    # Normal camera antialiasing provides no deep/color-matched swath outside
    # the soft silhouette and is already handled by the local optical pass.
    confirmed = (a <= .01) & (exterior_distance[y, x] >= 6) & confident
    confirmed &= np.isfinite(best) & (order >= .8) & (back.astype(np.int32)-before >= 375)
    exterior_support = np.zeros(alpha.shape, np.uint8)
    exterior_support[y, x] = confirmed
    exterior_support = cv2.morphologyEx(exterior_support, cv2.MORPH_OPEN, _ELLIPSE_3).astype(bool)
    if np.count_nonzero(exterior_support) < 32:
        return None
    leakage_distance = cv2.distanceTransform((~exterior_support).astype(np.uint8), cv2.DIST_L2, 5)[y, x]
    connected = leakage_distance <= max(45, radius*.55)
    unambiguous_wall = (a < .05) & (bg_error < .051) & (back-before > 160)
    usable = connected | unambiguous_wall
    good = np.isfinite(best) & usable & (confident | fractional) & (order > .15)
    # Keep the measured matte unless the RGB mixture provides clear evidence.
    mixture = np.where(energy > .008, a+.30*np.clip(projection-a, -.28, .28), a)
    mixture = np.where(a < .05, 0, mixture)
    support = np.zeros(alpha.shape, np.float32)
    support[y, x] = good
    density = box_mean(support, 5)[y, x]
    pure = a < .05
    color_weight = np.where(pure, 1-smooth(.045, .105, bg_error), 1-smooth(.052, .095, residual))
    reach_weight = 1-smooth(radius*.74, radius, distance[y, x])
    coherent = 1-smooth(.024,.063,bg_error)
    outer_weight = np.where(pure & confident, .92*coherent*smooth(.17,.60,density), 0)
    broad = np.maximum(smooth(.34, .88, density),outer_weight)*color_weight*reach_weight
    strength = (coherent_core*broad+(1-coherent_core)*smooth(.42, .88, density))*order
    active = np.isfinite(best) & usable & (best < .15) & (strength > .015)
    active &= (a < .05) | fractional | confident
    # Average coherent finite samples in the footprint so individual seed
    # assignments do not stamp their own discontinuities into a flat wall.
    depth_samples = np.zeros(alpha.shape, np.float32)
    weights = support.copy()
    weights[y, x] *= back <= FAR
    depth_samples[y, x] = weights[y, x]*np.minimum(FAR, back)
    average = box_mean(depth_samples, 4)[y, x] / np.maximum(.001, box_mean(weights, 4)[y, x])
    stable_back = np.rint(back + np.clip(average-back, -500, 500)*.85).astype(np.int32)
    back = np.where(back <= FAR, np.maximum(original+1, stable_back), back)
    softened_depth = np.rint(before + strength*(back-before))
    pure_finite = pure | (mixture <= .02)
    fg_depth = np.where(pure_finite, softened_depth, fg_depth)
    back = np.where(pure_finite, softened_depth, back)
    mixture = np.where(pure_finite, 1, 1-strength*(1-mixture))
    B = np.minimum(B, I/np.maximum(1-mixture[:, None], .001))
    # Keep the front on its stable side of the camera ramp.
    fg_depth = np.minimum(back, fg_depth)
    pp, qq = pack_matte(fg_depth[active], back[active], mixture[active], B[active])
    store_pure_background(pp, qq, pure[active], softened_depth[active], I[active])
    return y[active], x[active], pp, qq, B[active]


def candidate_for_subject(variant,alpha,primary,optical,linear,norm,valid,ratio):
    h,w=primary.shape
    old_near=(primary&MISSING).astype(np.uint16)
    old_far=((primary>>12)&MISSING).astype(np.uint16)
    sky=old_near==SKY
    dim=max(h,w)
    near_reach=max(64,round(dim*.08))
    far_reach=max(128,round(dim*.15))
    opaque = (alpha>=.95)&valid&(old_near<=FAR)
    exterior=(alpha<=.02)&(valid|sky)&(old_near<MISSING)
    if not opaque.any() and alpha.max()>.26 and np.any(exterior&valid):
        ref=np.percentile(norm[exterior&valid],65)
        opaque=(alpha>=max(.16,.35*alpha.max()))&valid&(norm<ref-.02)
    if not np.any(opaque) or not np.any(exterior):
        return None
    inner=cv2.distanceTransform(opaque.astype(np.uint8),cv2.DIST_L2,5)
    outer=cv2.distanceTransform(exterior.astype(np.uint8),cv2.DIST_L2,5)
    depth_radius=np.clip(round(ratio*.75)+3,4,11)
    zi=np.round(norm*FAR).astype(np.uint16)
    k=np.ones((5,5),np.uint8)
    stable=(cv2.dilate(zi,k)-cv2.erode(zi,k))<=165
    fg_seed=(inner>=depth_radius)&stable
    if not fg_seed.any():
        fg_seed=(inner>=depth_radius)
    if not fg_seed.any():
        fg_seed=inner>=min(max(1,inner.max()),2)
    bg_seed=(outer>=np.clip(depth_radius+1,6,10))
    if not bg_seed.any():
        bg_seed=outer>=min(max(1,outer.max()),2)
    # Distance on the original grid is retained for sparse/isolated hair.
    fd=cv2.distanceTransform((~fg_seed).astype(np.uint8),cv2.DIST_L2,5)
    minima=interior_minima(alpha)
    shape=(alpha>=.5).astype(np.uint8)
    shell=cv2.morphologyEx(shape,cv2.MORPH_CLOSE,_ELLIPSE_15).astype(bool)
    context = shell | (alpha>.008)
    pockets=(alpha<.35)&minima&context&(fd<near_reach)&(old_far<MISSING)&(old_far>old_near.astype(np.int32)+24)
    y,x=np.nonzero(((alpha>.006)&(alpha<.994)|(pockets))&(fd<=near_reach))
    if not len(y):
        return None
    scale=min(1,512/dim)
    sz=(max(1,round(w*scale)),max(1,round(h*scale)))
    low_rgb=grid(linear,sz)
    guide=guide_luma(low_rgb)
    I=linear[y,x]
    radii_near=[max(1,round(r*scale)) for r in (6,21,39,near_reach)]
    radii_far=[max(1,round(r*scale)) for r in (6,23,49,far_reach)]
    fg,fs=sampled_fit(fg_seed,norm,low_rgb,guide,sz,radii_near,y,x,I,alpha.shape)
    zbg=np.where(sky|(old_near==FAR),np.float32(1),norm)
    late_depth=np.minimum(old_far,FAR).astype(np.float32)/FAR
    bg,bs=sampled_fit(bg_seed,zbg,low_rgb,guide,sz,radii_far,y,x,I,alpha.shape,sky,
                      (pockets,late_depth,old_far==SKY))
    if fg is None or bg is None:
        return None
    zf=np.round(fg[:,3]*FAR).astype(np.int32)
    zb=np.round(bg[:,3]*FAR).astype(np.int32)
    zb=np.where((bg[:,4]>.75)&(bg[:,3]>.95),SKY,zb)
    aa=alpha[y,x]
    gas=zb-zf
    inset=pockets[y,x]
    complexity=cv2.boxFilter(((alpha>.035)&(alpha<.965)).astype(np.float32),-1,(9,9))[y,x]
    natural=smooth(.115,.50,complexity)
    direction=smooth(6,12+24*(1-natural),gas)
    plateau=(bs>.00018)&(fs>.00018)
    F,B=fg[:,:3],bg[:,:3]
    difference=F-B
    energy=np.einsum("ij,ij->i",difference,difference)
    proj=np.clip(np.einsum("ij,ij->i",I-B,difference)/np.maximum(.0001,energy),0,1)
    err=np.sqrt(np.mean((I-B-proj[:,None]*difference)**2,axis=1))
    match=1-smooth(.063+.027*natural,.21+.10*natural,err)
    proof=smooth(.004,.045,energy)*(1-smooth(.028,.16,err))
    clear_background = (aa <= .18) & (proj <= .042) & (rgb_distance(I,B) < .022)
    clear_background &= (err < .017) & (energy > .025) & plateau & (gas >= 300) & (zb <= FAR)
    # A color match alone cannot collapse a soft edge on a subject that spans
    # several depths. Those edges retain the continuous color-guided matte.
    clear_background &= np.ptp(np.percentile(old_near[fg_seed],(5,95))) <= 700
    confirmed_background = np.zeros(alpha.shape,np.float32)
    confirmed_background[y,x] = clear_background
    clear_background &= box_mean(confirmed_background,2)[y,x] >= .12
    if variant!="oracle":
        aa=np.clip(aa+.34*np.clip(proj-aa,-.35,.25)*proof*direction,0,1)
        disagree=smooth(.19,.49,np.abs(aa-proj))
        match*=1-(.88-.50*natural)*disagree*smooth(.005,.07,energy)
    fringe=smooth(.005,.043,np.minimum(aa,1-aa))
    confidence=np.maximum(fringe,.68*inset)*direction*match
    # A rare sparse endpoint lookup carries lower evidence. Keep the original
    # scene response in areas without a confirmed far sample.
    confidence *= np.where(plateau,1,.40)
    if variant!="oracle":
        y0,y1=np.maximum(0,y-3),np.minimum(h-1,y+3)
        x0,x1=np.maximum(0,x-3),np.minimum(w-1,x+3)
        dy = alpha[y1,x]-alpha[y0,x]
        dx = alpha[y,x1]-alpha[y,x0]
        normgrad=np.maximum(.001,np.hypot(dx,dy))
        camera_dy = norm[y1,x]-norm[y0,x]
        camera_dx = norm[y,x1]-norm[y,x0]
        ordered = -(camera_dy*dy+camera_dx*dx)*FAR/normgrad
        disagreement = smooth(1,16,-ordered)
        # Curly hair may have a measurable plateau with no resolvable camera
        # gradient on single fibres. Suppress only confident reverse gradients.
        confidence *= 1-.96*disagreement*(1-.8*natural)*(~inset)
    if variant=="oracle":
        confidence*=np.where(gas>6,1,0)
    F_own=unmix_foreground(I,aa,B,F)
    a=aa[:,None]
    residual=I-a*F_own-(1-a)*B
    correction=(1-a)*residual/((1-a)**2+.035*a*a+1e-4)
    correction=sparse_lowpass(alpha.shape,y,x,correction,aa)
    clean=np.minimum(np.clip(B+correction,0,1),I/np.maximum(1-a,.0001))
    clean=np.where(a<=.04,I,clean)
    return y,x,zf,zb,aa,clean,confidence,gas,direction,plateau,natural,inset,I,F_own,fg_seed,bg_seed,clear_background


def subject_gaps(alpha, primary, optical, rgb):
    """Recover a distant surface in negative space between thin foreground parts."""
    near, far = depth_planes(primary)
    h, w = near.shape
    core = cv2.erode((alpha >= .88).astype(np.uint8), _ELLIPSE_7).astype(bool) & (near <= FAR)
    distance, index = sample_continuation(core)
    if index is None:
        return None
    local_front = near.ravel()[index].astype(np.int32)
    z = near.astype(np.int32)
    back_seed = (alpha <= .02) & (near <= FAR) & (z >= local_front+415)
    bg_distance, background = sample_continuation(back_seed)
    if background is None:
        return None
    protected = unmasked_foreground(alpha, near, local_front, back_seed, rgb)
    k = np.ones((5,5), np.uint8)
    stable = cv2.dilate(near,k)-cv2.erode(near,k) < 115
    fore_seed = (core | ((distance <= 17) & (z <= local_front+110))) & stable & (near <= FAR)
    _, foreground = sample_continuation(fore_seed)
    if foreground is None:
        return None
    reach = int(np.clip(max(h,w)*.07, 34, 78))
    y,x = np.nonzero((alpha < .42) & (far != SKY) & (distance <= reach) & (bg_distance <= reach)
                     & (near <= FAR) & (z <= local_front+445) & ~protected)
    if not len(y):
        return None
    I = rgb[y,x]
    source = rgb.reshape(-1,3)
    F = source[foreground[y,x]]
    front = near.ravel()[foreground[y,x]]
    original = z[y,x]
    original_alpha = (.14*(primary[y,x]>>24)+.86*(optical[y,x]>>24))/255
    old_back = far[y,x]
    before = np.where(old_back<=FAR,original*original_alpha+old_back*(1-original_alpha),original)
    optimal = np.full(len(y),np.inf,np.float32)
    pick = background[y,x].copy()

    def consider(seed, limit):
        spatial = np.hypot(seed//w-y,seed%w-x)
        deep = near.ravel()[seed].astype(np.int32)
        score = rgb_distance(I,source[seed])+.04*spatial/reach
        eligible = (deep-before >= 430) & (spatial <= limit) & (deep-front.astype(np.int32) >= 500)
        better = eligible & (score < optimal)
        pick[better], optimal[better] = seed[better], score[better]

    for dy,dx in ((0,0),(-18,0),(18,0),(0,-18),(0,18)):
        consider(background[np.clip(y+dy,0,h-1),np.clip(x+dx,0,w-1)],reach)

    # Compare against the color clusters of actual far samples. Nearest-only
    # spatial support often picks one dark truss even beside a pale building.
    palette = np.flatnonzero(back_seed & (distance <= 2.35*reach))[::3]
    if len(palette) >= 8:
        spatial_weight = .15/reach

        def features(colors, rows, columns):
            return np.column_stack((np.sqrt(colors), rows*spatial_weight, columns*spatial_weight)).astype(np.float32)

        cloud = features(source[palette],palette//w,palette%w)
        # FLANN randomizes its trees. A scene rendered in a batch must use the
        # same color neighbors when the desktop worker renders it on its own.
        cv2.setRNGSeed(0)
        knn = cv2.flann_Index(cloud,dict(algorithm=1,trees=3))
        matches,_ = knn.knnSearch(features(I,y,x),8,params=dict(checks=24))
        for neighbors in matches.T:
            consider(palette[neighbors],reach*1.45)
    B = source[pick]
    depth = near.ravel()[pick]
    mix, residual, energy = rgb_matte(I,F,B)
    bg_error, fg_error = rgb_distance(I,B),rgb_distance(I,F)
    # A solid bright/dark mismatch alone can be a sign or a specular highlight.
    # Compare both local color clusters and demand spatially consistent support.
    affinity = smooth(.025,.085,fg_error-bg_error)
    likelihood = affinity*(1-smooth(.033,.064,bg_error))*(1-smooth(.12,.35,mix))
    likelihood *= (1-smooth(.023,.065,residual))*smooth(.012,.055,energy)
    likelihood *= np.isfinite(optimal)*(1-smooth(reach*.7,reach,distance[y,x]))
    # A coherent near plateau can have materials absent from the subject
    # mask, such as a dark roof frame around its light-colored sign.
    likelihood *= smooth(70,126,original-local_front[y,x])
    field = np.zeros(near.shape,np.float32)
    field[y,x] = likelihood
    support = box_mean(field,2)[y,x]
    strength = likelihood*smooth(.10,.40,support)
    selected = strength >= .42
    if not selected.any():
        return None
    # Fine hair can match a distant patch by chance. A background opening
    # needs an interior supported by more than a one-pixel contour.
    pockets = np.zeros(near.shape,np.uint8)
    pockets[y[selected],x[selected]] = 1
    count, labels, stats, _ = cv2.connectedComponentsWithStats(pockets,connectivity=8)
    interior = cv2.distanceTransform(pockets,cv2.DIST_L2,5) >= 2.2
    cores = np.bincount(labels[interior],minlength=count)
    accepted = (stats[:,cv2.CC_STAT_AREA] >= 28) & (cores >= 2)
    selected &= accepted[labels[y,x]]
    if not selected.any():
        return None
    y,x,front,depth,B,strength,mix,before = (a[selected] for a in (y,x,front,depth,B,strength,mix,before))
    remainder = np.clip(1-strength+strength*mix,0,1)
    B = np.minimum(B,rgb[y,x]/np.maximum(1-remainder[:,None],.001))
    p,q=pack_matte(front,depth,remainder,B)
    correction = smooth(.42,.86,strength)*(1-mix)
    repaired = np.rint(before + correction*(depth-before))
    store_pure_background(p, q, alpha[y,x]<.05, repaired, rgb[y,x])
    return y,x,p,q


def make_candidate(case, folder, variant, alpha, primary, optical, linear, original_rgb, norm, metric, valid, ratio,
                   scene=None, tiers=("raw", "guard", "optical")):
    begin=perf_counter()
    h,w=primary.shape
    cache_time=0
    if scene is None:
        t=perf_counter()
        scene=prepare_scene(primary,optical,linear)
        cache_time=perf_counter()-t
    sy,sx,sp,sq,scolor,sg=scene
    use=(alpha[sy,sx]<=.01)
    sy,sx,sp,sq,scolor,sg=(v[use] for v in (sy,sx,sp,sq,scolor,sg))
    halo=exterior_halo(alpha,primary,optical,linear)
    gaps=subject_gaps(alpha,primary,optical,linear) if variant!='oracle' else None
    subject=candidate_for_subject(variant,alpha,primary,optical,linear,norm,valid,ratio)
    metrics={}
    if subject is not None:
        y,x,zf,zb,a,color,confidence,gap,direction,plateau,natural,pockets,I,F,fg_seed,bg_seed,clear_background=subject
        p,q=primary[y,x],optical[y,x]
        raw=(gap>6)*np.minimum(1,direction*1.25)*np.where(plateau,1,.65)
        if variant=="oracle":
            raw=(gap>6)*direction
        optical_weight=confidence*smooth(.010,.056,np.minimum(a,1-a))
        optical_weight=np.maximum(optical_weight,confidence*.70*pockets)
        guarded=pack_pair(p,q,zf,zb,a,color,confidence)
        reduction=bound_steps(primary,optical,y,x,guarded,np.ones_like(confidence),linear,original_rgb,
                              np.where(pockets,.32,.005+.08*natural),joint=True) if variant!="oracle" else 1
        weights=(raw,confidence*reduction,optical_weight*reduction)
        fields=[pack_pair(p,q,zf,zb,a,color,g.astype(np.float32)) for g in weights]
    else:
        fields=[None]*3
    compute_done=perf_counter()
    pack_seconds=0.
    for label,field in zip(("raw","guard","optical"),fields,strict=True):
        if label not in tiers:
            continue
        packing=perf_counter()
        candidate_p,candidate_q=primary.copy(),optical.copy()
        if variant!="oracle":
            candidate_p[sy,sx],candidate_q[sy,sx]=sp,sq
        if field is not None:
            # On an actually modified subject pixel, its explicit matte wins.
            changed=(field[0]!=p)|(field[1]!=q)
            candidate_p[y[changed],x[changed]]=field[0][changed]
            candidate_q[y[changed],x[changed]]=field[1][changed]
        else:
            changed=np.zeros(0,bool)
        if halo is not None:
            hy,hx,hp,hq,_=halo
            # At the selected subject edge the clean backdrop takes priority.
            candidate_p[hy,hx],candidate_q[hy,hx]=hp,hq
        if gaps is not None:
            gy,gx,gp,gq=gaps
            candidate_p[gy,gx],candidate_q[gy,gx]=gp,gq
        if subject is not None and variant != 'oracle' and clear_background.any():
            # Low trimap coverage can survive outside real fur as a dark line.
            # Where RGB confirms the background, store just its finite depth.
            yy,xx=y[clear_background],x[clear_background]
            current, current_far = depth_planes(candidate_p[yy,xx])
            stable = (current_far == MISSING) & (current <= FAR)
            depth = np.maximum(zb[clear_background],np.where(stable,current,0))
            pp,qq=candidate_p[yy,xx],candidate_q[yy,xx]
            store_pure_background(pp,qq,np.ones(len(yy),bool),depth,linear[yy,xx])
            candidate_p[yy,xx],candidate_q[yy,xx]=pp,qq
        metrics[label]=dict(halo_pixels=len(halo[0]) if halo is not None else 0,pixels=int(changed.sum()),scene_edge_pixels=int(np.count_nonzero(sg>=.006)) if variant!="oracle" else 0)
        pack_seconds+=perf_counter()-packing
        write_coverage(folder/f"rgb-{variant}-{label}.dcov",candidate_p,candidate_q)
        if WRITE_DIAGNOSTICS:
            full=(.14*(candidate_p>>24)+.86*(candidate_q>>24)).astype(np.float32)/255
            show(folder/f"{variant}-{label}-effective-alpha.png",full)
    if WRITE_DIAGNOSTICS:
        influence=np.zeros(alpha.shape,np.float32)
        backdrop=np.zeros_like(linear)
        if variant!="oracle":
            influence[sy,sx]=sg
            backdrop[sy,sx]=encode(scolor)*sg[:,None]
        visual=alpha.copy()
        if subject is not None:
            influence[y,x]=np.maximum(influence[y,x],confidence)
            backdrop[y,x]=encode(color)*(confidence>0)[:,None]
            visual[y,x]=a
        if halo is not None:
            hy,hx,hp,_,hb=halo
            influence[hy,hx]=1
            backdrop[hy,hx]=encode(hb)
            visual[hy,hx]=np.where((hp >> 12 & MISSING)==MISSING,0,(hp >> 24)/255)
        show(folder/f"{variant}-influence.png",influence)
        show(folder/f"{variant}-continued-background.png",backdrop)
        show(folder/f"{variant}-refined-alpha.png",visual)
    return dict(variant=variant,seconds=compute_done-begin+pack_seconds,scene_cached_seconds=cache_time,
                interior_gap_seeds=int(pockets.sum()) if subject is not None else 0,
                front_seed=int(fg_seed.sum()) if subject is not None else 0,
                back_seed=int(bg_seed.sum()) if subject is not None else 0,variants=metrics)

def truth():
    for c in CASES:
        if c["Id"] not in {"optical-high","optical-low"}:continue
        name=c["Id"]
        a=np.load(ROOT/"inputs"/f"{name}-alpha.npy")
        h,w=a.shape
        yy,xx=np.indices((h,w),np.float32)
        # Trace the thick face only. Coarse calibration deliberately misses
        # the hairline branch and internal pinholes in the optical source.
        edge=191.2+6.6*np.sin(.075*(yy+.5))+.8*np.sin(1.17*(yy+.5))
        fg=(xx+.5)<edge
        sample=gaussian(2*np.float32(fg)+9*np.float32(~fg),1.9)
        reduced=cv2.resize(sample,(60,40),interpolation=cv2.INTER_AREA)
        with (ROOT/"inputs"/f"{name}.truth-depth").open("wb") as f:
            f.write(struct.pack("<ii",60,40)); reduced.astype("<f4").tofile(f)

def main(only=None):
    for case in CASES:
        if only is not None and case["Id"] != only:continue
        folder=ROOT/"results"/case["Id"]
        w,h,primary,optical=read_coverage(folder/"depth16.dcov")
        with Image.open(folder/"original.png") as src:
            rgb=np.asarray(src.convert("RGB"),np.float32)/255
        norm,metric,valid,ratio=nearest_camera(folder/"shared.map",w,h)
        linear=decode(rgb)
        scene=prepare_scene(primary,optical,linear)
        if not case["Synthetic"]:
            yy,xx,pp,qq,_,_=scene
            scene_p,scene_q=primary.copy(),optical.copy()
            scene_p[yy,xx],scene_q[yy,xx]=pp,qq
            write_coverage(folder/"rgb-unmasked-optical.dcov",scene_p,scene_q)
        entries=[]
        for m in ("auto","click","oracle") if case["Synthetic"] else ("auto","click","box"):
            if m=="oracle":
                alpha=np.load(ROOT/"inputs"/f"{case['Id']}-alpha.npy")
                show(folder/"oracle-alpha.png",alpha)
            else:
                alpha=np.fromfile(folder/f"{m}-alpha.raw",np.uint8).reshape(h,w)/np.float32(255)
            entries.append(make_candidate(case,folder,m,alpha,primary,optical,linear,rgb,norm,metric,valid,ratio,scene=scene))
        (folder/"continuation.json").write_text(json.dumps(entries,indent=2),encoding="utf8")
        print(case["Id"], [(b["variant"],b["variants"]["guard"]["pixels"], round(b["seconds"],2)) for b in entries],
              "automatic scene edges",len(scene[0]),flush=True)

if __name__=="__main__":
    import sys
    cv2.setNumThreads(6)
    if "truth" in sys.argv:truth()
    else:main(sys.argv[1] if len(sys.argv)>1 else None)
