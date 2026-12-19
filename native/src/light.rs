use rayon::prelude::*;

use crate::state::EngineState;
use crate::Vec3;

#[cfg(not(all(target_arch = "x86_64", target_feature = "avx2")))]
use wide::{f32x8, CmpLt};

/// Portable fallback 8x8 f32 matrix transpose.
#[cfg(not(all(target_arch = "x86_64", target_feature = "avx2")))]
#[inline(always)]
fn transpose_8x8_f32(src: &[[f32; 8]; 8]) -> [[f32; 8]; 8] {
    let mut dst = [[0.0f32; 8]; 8];
    for r in 0..8 {
        for c in 0..8 {
            dst[c][r] = src[r][c];
        }
    }
    dst
}

/// True in-register AVX2 8x8 f32 matrix transpose (24 vector shuffle/unpack/permute ops).
/// Used both on compile-time AVX2 builds and via runtime `is_x86_feature_detected!("avx2")`
/// dispatch on portable `x86-64` builds.
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn transpose_8x8_f32_avx2(src: &[[f32; 8]; 8]) -> [[f32; 8]; 8] {
    use core::arch::x86_64::*;
    let r0 = _mm256_loadu_ps(src[0].as_ptr());
    let r1 = _mm256_loadu_ps(src[1].as_ptr());
    let r2 = _mm256_loadu_ps(src[2].as_ptr());
    let r3 = _mm256_loadu_ps(src[3].as_ptr());
    let r4 = _mm256_loadu_ps(src[4].as_ptr());
    let r5 = _mm256_loadu_ps(src[5].as_ptr());
    let r6 = _mm256_loadu_ps(src[6].as_ptr());
    let r7 = _mm256_loadu_ps(src[7].as_ptr());

    let t0 = _mm256_unpacklo_ps(r0, r1);
    let t1 = _mm256_unpackhi_ps(r0, r1);
    let t2 = _mm256_unpacklo_ps(r2, r3);
    let t3 = _mm256_unpackhi_ps(r2, r3);
    let t4 = _mm256_unpacklo_ps(r4, r5);
    let t5 = _mm256_unpackhi_ps(r4, r5);
    let t6 = _mm256_unpacklo_ps(r6, r7);
    let t7 = _mm256_unpackhi_ps(r6, r7);

    let tt0 = _mm256_shuffle_ps::<0x44>(t0, t2);
    let tt1 = _mm256_shuffle_ps::<0xEE>(t0, t2);
    let tt2 = _mm256_shuffle_ps::<0x44>(t1, t3);
    let tt3 = _mm256_shuffle_ps::<0xEE>(t1, t3);
    let tt4 = _mm256_shuffle_ps::<0x44>(t4, t6);
    let tt5 = _mm256_shuffle_ps::<0xEE>(t4, t6);
    let tt6 = _mm256_shuffle_ps::<0x44>(t5, t7);
    let tt7 = _mm256_shuffle_ps::<0xEE>(t5, t7);

    let mut dst = [[0.0f32; 8]; 8];
    _mm256_storeu_ps(dst[0].as_mut_ptr(), _mm256_permute2f128_ps::<0x20>(tt0, tt4));
    _mm256_storeu_ps(dst[1].as_mut_ptr(), _mm256_permute2f128_ps::<0x20>(tt1, tt5));
    _mm256_storeu_ps(dst[2].as_mut_ptr(), _mm256_permute2f128_ps::<0x20>(tt2, tt6));
    _mm256_storeu_ps(dst[3].as_mut_ptr(), _mm256_permute2f128_ps::<0x20>(tt3, tt7));
    _mm256_storeu_ps(dst[4].as_mut_ptr(), _mm256_permute2f128_ps::<0x31>(tt0, tt4));
    _mm256_storeu_ps(dst[5].as_mut_ptr(), _mm256_permute2f128_ps::<0x31>(tt1, tt5));
    _mm256_storeu_ps(dst[6].as_mut_ptr(), _mm256_permute2f128_ps::<0x31>(tt2, tt6));
    _mm256_storeu_ps(dst[7].as_mut_ptr(), _mm256_permute2f128_ps::<0x31>(tt3, tt7));
    dst
}

#[cfg(all(target_arch = "x86_64", target_feature = "avx2"))]
#[inline(always)]
fn transpose_8x8_f32(src: &[[f32; 8]; 8]) -> [[f32; 8]; 8] {
    unsafe { transpose_8x8_f32_avx2(src) }
}

/// Portable fallback 8x8 byte transpose (used for packed LightMaskMode indices).
#[cfg(not(all(target_arch = "x86_64", target_feature = "sse2")))]
#[inline(always)]
fn transpose_8x8_u8(src: &[[u8; 8]; 8]) -> [[u8; 8]; 8] {
    let mut dst = [[0u8; 8]; 8];
    for r in 0..8 {
        for c in 0..8 {
            dst[c][r] = src[r][c];
        }
    }
    dst
}

/// In-register SSE2 8x8 byte matrix transpose (12 vector unpack ops for 64 bytes).
#[cfg(all(target_arch = "x86_64", target_feature = "sse2"))]
#[inline(always)]
fn transpose_8x8_u8(src: &[[u8; 8]; 8]) -> [[u8; 8]; 8] {
    use core::arch::x86_64::*;
    unsafe {
        let r0 = _mm_loadl_epi64(src[0].as_ptr() as *const __m128i);
        let r1 = _mm_loadl_epi64(src[1].as_ptr() as *const __m128i);
        let r2 = _mm_loadl_epi64(src[2].as_ptr() as *const __m128i);
        let r3 = _mm_loadl_epi64(src[3].as_ptr() as *const __m128i);
        let r4 = _mm_loadl_epi64(src[4].as_ptr() as *const __m128i);
        let r5 = _mm_loadl_epi64(src[5].as_ptr() as *const __m128i);
        let r6 = _mm_loadl_epi64(src[6].as_ptr() as *const __m128i);
        let r7 = _mm_loadl_epi64(src[7].as_ptr() as *const __m128i);

        let a01 = _mm_unpacklo_epi8(r0, r1);
        let a23 = _mm_unpacklo_epi8(r2, r3);
        let a45 = _mm_unpacklo_epi8(r4, r5);
        let a67 = _mm_unpacklo_epi8(r6, r7);

        let b0 = _mm_unpacklo_epi16(a01, a23);
        let b1 = _mm_unpackhi_epi16(a01, a23);
        let b2 = _mm_unpacklo_epi16(a45, a67);
        let b3 = _mm_unpackhi_epi16(a45, a67);

        let c01 = _mm_unpacklo_epi32(b0, b2);
        let c23 = _mm_unpackhi_epi32(b0, b2);
        let c45 = _mm_unpacklo_epi32(b1, b3);
        let c67 = _mm_unpackhi_epi32(b1, b3);

        let mut dst = [[0u8; 8]; 8];
        _mm_storel_epi64(dst[0].as_mut_ptr() as *mut __m128i, c01);
        _mm_storel_epi64(dst[1].as_mut_ptr() as *mut __m128i, _mm_srli_si128::<8>(c01));
        _mm_storel_epi64(dst[2].as_mut_ptr() as *mut __m128i, c23);
        _mm_storel_epi64(dst[3].as_mut_ptr() as *mut __m128i, _mm_srli_si128::<8>(c23));
        _mm_storel_epi64(dst[4].as_mut_ptr() as *mut __m128i, c45);
        _mm_storel_epi64(dst[5].as_mut_ptr() as *mut __m128i, _mm_srli_si128::<8>(c45));
        _mm_storel_epi64(dst[6].as_mut_ptr() as *mut __m128i, c67);
        _mm_storel_epi64(dst[7].as_mut_ptr() as *mut __m128i, _mm_srli_si128::<8>(c67));
        dst
    }
}

/// Copies an 8-row strip from vertical AoSoA (`v`) into horizontal AoSoA (`dst_strip`)
/// using contiguous 8x8 block reads and writes (L1-friendly, no strided writes).
#[inline(always)]
fn transpose_v_to_h_strip_f32_with<F: Fn(&[[f32; 8]; 8]) -> [[f32; 8]; 8]>(
    v: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    v_strip: usize,
    sy: usize,
    transpose: F,
) {
    let y_base = sy * 8;
    let y_lanes = (h - y_base).min(8);
    let strips_x = w.div_ceil(8);

    if y_lanes == 8 {
        let full_sx = w / 8;
        for sx in 0..full_sx {
            let v_block_base = sx * v_strip + y_base * 8;
            let mut block = [[0.0f32; 8]; 8];
            for r in 0..8 {
                let off = v_block_base + r * 8;
                block[r].copy_from_slice(&v[off..off + 8]);
            }
            let t = transpose(&block);
            let x_base = sx * 8;
            for c in 0..8 {
                let h_off = (x_base + c) * 8;
                dst_strip[h_off..h_off + 8].copy_from_slice(&t[c]);
            }
        }
        if full_sx < strips_x {
            let sx = full_sx;
            let v_block_base = sx * v_strip + y_base * 8;
            let mut block = [[0.0f32; 8]; 8];
            for r in 0..8 {
                let off = v_block_base + r * 8;
                block[r].copy_from_slice(&v[off..off + 8]);
            }
            let t = transpose(&block);
            let x_base = sx * 8;
            let x_lanes = w - x_base;
            for c in 0..x_lanes {
                let h_off = (x_base + c) * 8;
                dst_strip[h_off..h_off + 8].copy_from_slice(&t[c]);
            }
        }
    } else {
        for sx in 0..strips_x {
            let v_block_base = sx * v_strip + y_base * 8;
            let mut block = [[0.0f32; 8]; 8];
            for r in 0..y_lanes {
                let off = v_block_base + r * 8;
                block[r].copy_from_slice(&v[off..off + 8]);
            }
            let t = transpose(&block);
            let x_base = sx * 8;
            let x_lanes = (w - x_base).min(8);
            for c in 0..x_lanes {
                let h_off = (x_base + c) * 8;
                dst_strip[h_off..h_off + 8].copy_from_slice(&t[c]);
            }
        }
    }
}

#[cfg(all(target_arch = "x86_64", not(target_feature = "avx2")))]
#[target_feature(enable = "avx2")]
unsafe fn transpose_v_to_h_strip_f32_avx2(
    v: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    v_strip: usize,
    sy: usize,
) {
    transpose_v_to_h_strip_f32_with(v, dst_strip, w, h, v_strip, sy, |b| {
        transpose_8x8_f32_avx2(b)
    });
}

#[inline(always)]
fn transpose_v_to_h_strip_f32(
    v: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    v_strip: usize,
    sy: usize,
    use_avx2: bool,
) {
    #[cfg(all(target_arch = "x86_64", not(target_feature = "avx2")))]
    {
        if use_avx2 {
            unsafe { transpose_v_to_h_strip_f32_avx2(v, dst_strip, w, h, v_strip, sy) };
            return;
        }
    }
    let _ = use_avx2;
    transpose_v_to_h_strip_f32_with(v, dst_strip, w, h, v_strip, sy, transpose_8x8_f32);
}

/// Copies an 8-column strip from horizontal AoSoA (`h_buf`) into vertical AoSoA (`dst_strip`).
#[inline(always)]
fn transpose_h_to_v_strip_f32_with<F: Fn(&[[f32; 8]; 8]) -> [[f32; 8]; 8]>(
    h_buf: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    h_strip: usize,
    sx: usize,
    transpose: F,
) {
    let x_base = sx * 8;
    let x_lanes = (w - x_base).min(8);
    let strips_y = h.div_ceil(8);

    if x_lanes == 8 {
        let full_sy = h / 8;
        for sy in 0..full_sy {
            let h_block_base = sy * h_strip + x_base * 8;
            let mut block = [[0.0f32; 8]; 8];
            for r in 0..8 {
                let off = h_block_base + r * 8;
                block[r].copy_from_slice(&h_buf[off..off + 8]);
            }
            let t = transpose(&block);
            let y_base = sy * 8;
            for c in 0..8 {
                let v_off = (y_base + c) * 8;
                dst_strip[v_off..v_off + 8].copy_from_slice(&t[c]);
            }
        }
        if full_sy < strips_y {
            let sy = full_sy;
            let h_block_base = sy * h_strip + x_base * 8;
            let mut block = [[0.0f32; 8]; 8];
            for r in 0..8 {
                let off = h_block_base + r * 8;
                block[r].copy_from_slice(&h_buf[off..off + 8]);
            }
            let t = transpose(&block);
            let y_base = sy * 8;
            let y_lanes = h - y_base;
            for c in 0..y_lanes {
                let v_off = (y_base + c) * 8;
                dst_strip[v_off..v_off + 8].copy_from_slice(&t[c]);
            }
        }
    } else {
        for sy in 0..strips_y {
            let h_block_base = sy * h_strip + x_base * 8;
            let mut block = [[0.0f32; 8]; 8];
            for r in 0..x_lanes {
                let off = h_block_base + r * 8;
                block[r].copy_from_slice(&h_buf[off..off + 8]);
            }
            let t = transpose(&block);
            let y_base = sy * 8;
            let y_lanes = (h - y_base).min(8);
            for c in 0..y_lanes {
                let v_off = (y_base + c) * 8;
                dst_strip[v_off..v_off + 8].copy_from_slice(&t[c]);
            }
        }
    }
}

#[cfg(all(target_arch = "x86_64", not(target_feature = "avx2")))]
#[target_feature(enable = "avx2")]
unsafe fn transpose_h_to_v_strip_f32_avx2(
    h_buf: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    h_strip: usize,
    sx: usize,
) {
    transpose_h_to_v_strip_f32_with(h_buf, dst_strip, w, h, h_strip, sx, |b| {
        transpose_8x8_f32_avx2(b)
    });
}

#[inline(always)]
fn transpose_h_to_v_strip_f32(
    h_buf: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    h_strip: usize,
    sx: usize,
    use_avx2: bool,
) {
    #[cfg(all(target_arch = "x86_64", not(target_feature = "avx2")))]
    {
        if use_avx2 {
            unsafe { transpose_h_to_v_strip_f32_avx2(h_buf, dst_strip, w, h, h_strip, sx) };
            return;
        }
    }
    let _ = use_avx2;
    transpose_h_to_v_strip_f32_with(h_buf, dst_strip, w, h, h_strip, sx, transpose_8x8_f32);
}

/// Copies an 8-row strip of packed `u8` mask indices from vertical to horizontal AoSoA.
#[inline(always)]
fn transpose_v_to_h_strip_u8(
    v: &[u8],
    dst_strip: &mut [u8],
    w: usize,
    h: usize,
    v_strip: usize,
    sy: usize,
) {
    let y_base = sy * 8;
    let y_lanes = (h - y_base).min(8);
    let strips_x = w.div_ceil(8);

    for sx in 0..strips_x {
        let v_block_base = sx * v_strip + y_base * 8;
        let mut block = [[0u8; 8]; 8];
        for r in 0..y_lanes {
            let off = v_block_base + r * 8;
            block[r].copy_from_slice(&v[off..off + 8]);
        }
        let t = transpose_8x8_u8(&block);
        let x_base = sx * 8;
        let x_lanes = (w - x_base).min(8);
        for c in 0..x_lanes {
            let h_off = (x_base + c) * 8;
            dst_strip[h_off..h_off + 8].copy_from_slice(&t[c]);
        }
    }
}

#[derive(Clone, Copy)]
struct DecayLut {
    r: [f32; 8],
    g: [f32; 8],
    b: [f32; 8],
}

impl DecayLut {
    #[inline(always)]
    fn from_decays(decays: &[Vec3; 5]) -> Self {
        Self {
            r: [
                decays[0].x,
                decays[1].x,
                decays[2].x,
                decays[3].x,
                decays[4].x,
                decays[4].x,
                decays[4].x,
                decays[4].x,
            ],
            g: [
                decays[0].y,
                decays[1].y,
                decays[2].y,
                decays[3].y,
                decays[4].y,
                decays[4].y,
                decays[4].y,
                decays[4].y,
            ],
            b: [
                decays[0].z,
                decays[1].z,
                decays[2].z,
                decays[3].z,
                decays[4].z,
                decays[4].z,
                decays[4].z,
                decays[4].z,
            ],
        }
    }
}

/// Fused RGB forward + backward propagation on a single 8-lane AoSoA strip.
/// Running R, G, and B inside the same loop gives 3x independent recurrence chains
/// (3x ILP) and looks up decay values in-register via AVX2 `vpermps` from a 1-byte mask.
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn blur_strip_rgb_avx2<const USE_CUTOFF: bool>(
    sr: &mut [f32],
    sg: &mut [f32],
    sb: &mut [f32],
    sm: &[u8],
    steps: usize,
    lut: DecayLut,
    cutoff: f32,
) {
    use core::arch::x86_64::*;
    let n = steps * 8;
    debug_assert!(sr.len() >= n && sg.len() >= n && sb.len() >= n && sm.len() >= n);

    let lut_r = _mm256_loadu_ps(lut.r.as_ptr());
    let lut_g = _mm256_loadu_ps(lut.g.as_ptr());
    let lut_b = _mm256_loadu_ps(lut.b.as_ptr());
    let cutoff_v = _mm256_set1_ps(cutoff);

    let pr = sr.as_mut_ptr();
    let pg = sg.as_mut_ptr();
    let pb = sb.as_mut_ptr();
    let pm = sm.as_ptr();

    // Forward sweep: 0 .. steps
    let mut cr = _mm256_setzero_ps();
    let mut cg = _mm256_setzero_ps();
    let mut cb = _mm256_setzero_ps();
    let mut off = 0usize;
    while off < n {
        let idx = _mm256_cvtepu8_epi32(_mm_loadl_epi64(pm.add(off) as *const __m128i));
        let dr = _mm256_permutevar8x32_ps(lut_r, idx);
        let dg = _mm256_permutevar8x32_ps(lut_g, idx);
        let db = _mm256_permutevar8x32_ps(lut_b, idx);

        let mut br = _mm256_max_ps(_mm256_loadu_ps(pr.add(off)), cr);
        let mut bg = _mm256_max_ps(_mm256_loadu_ps(pg.add(off)), cg);
        let mut bb = _mm256_max_ps(_mm256_loadu_ps(pb.add(off)), cb);

        if USE_CUTOFF {
            // Bit-exact equivalent of `if b < cutoff { b = 0.0; }` (NaN stays NaN, -0.0 -> +0.0)
            let mr = _mm256_cmp_ps::<_CMP_LT_OQ>(br, cutoff_v);
            let mg = _mm256_cmp_ps::<_CMP_LT_OQ>(bg, cutoff_v);
            let mb = _mm256_cmp_ps::<_CMP_LT_OQ>(bb, cutoff_v);
            br = _mm256_andnot_ps(mr, br);
            bg = _mm256_andnot_ps(mg, bg);
            bb = _mm256_andnot_ps(mb, bb);
        }

        _mm256_storeu_ps(pr.add(off), br);
        _mm256_storeu_ps(pg.add(off), bg);
        _mm256_storeu_ps(pb.add(off), bb);

        cr = _mm256_mul_ps(br, dr);
        cg = _mm256_mul_ps(bg, dg);
        cb = _mm256_mul_ps(bb, db);
        off += 8;
    }

    // Backward sweep: steps - 1 ..= 0
    cr = _mm256_setzero_ps();
    cg = _mm256_setzero_ps();
    cb = _mm256_setzero_ps();
    let mut s = steps;
    while s > 0 {
        s -= 1;
        let off = s * 8;
        let idx = _mm256_cvtepu8_epi32(_mm_loadl_epi64(pm.add(off) as *const __m128i));
        let dr = _mm256_permutevar8x32_ps(lut_r, idx);
        let dg = _mm256_permutevar8x32_ps(lut_g, idx);
        let db = _mm256_permutevar8x32_ps(lut_b, idx);

        let mut br = _mm256_max_ps(_mm256_loadu_ps(pr.add(off)), cr);
        let mut bg = _mm256_max_ps(_mm256_loadu_ps(pg.add(off)), cg);
        let mut bb = _mm256_max_ps(_mm256_loadu_ps(pb.add(off)), cb);

        if USE_CUTOFF {
            let mr = _mm256_cmp_ps::<_CMP_LT_OQ>(br, cutoff_v);
            let mg = _mm256_cmp_ps::<_CMP_LT_OQ>(bg, cutoff_v);
            let mb = _mm256_cmp_ps::<_CMP_LT_OQ>(bb, cutoff_v);
            br = _mm256_andnot_ps(mr, br);
            bg = _mm256_andnot_ps(mg, bg);
            bb = _mm256_andnot_ps(mb, bb);
        }

        _mm256_storeu_ps(pr.add(off), br);
        _mm256_storeu_ps(pg.add(off), bg);
        _mm256_storeu_ps(pb.add(off), bb);

        cr = _mm256_mul_ps(br, dr);
        cg = _mm256_mul_ps(bg, dg);
        cb = _mm256_mul_ps(bb, db);
    }
}

#[cfg(all(target_arch = "x86_64", target_feature = "avx2"))]
#[inline(always)]
fn blur_strip_rgb_in_place<const USE_CUTOFF: bool>(
    sr: &mut [f32],
    sg: &mut [f32],
    sb: &mut [f32],
    sm: &[u8],
    steps: usize,
    lut: DecayLut,
    cutoff: f32,
) {
    unsafe { blur_strip_rgb_avx2::<USE_CUTOFF>(sr, sg, sb, sm, steps, lut, cutoff) }
}

/// Portable SIMD fallback for non-AVX2 targets.
#[cfg(not(all(target_arch = "x86_64", target_feature = "avx2")))]
#[inline(always)]
fn blur_strip_rgb_in_place<const USE_CUTOFF: bool>(
    sr: &mut [f32],
    sg: &mut [f32],
    sb: &mut [f32],
    sm: &[u8],
    steps: usize,
    lut: DecayLut,
    cutoff: f32,
) {
    let cutoff_v = f32x8::splat(cutoff);
    let mut cr = f32x8::ZERO;
    let mut cg = f32x8::ZERO;
    let mut cb = f32x8::ZERO;

    for s in 0..steps {
        let off = s * 8;
        let mut dr = [0.0f32; 8];
        let mut dg = [0.0f32; 8];
        let mut db = [0.0f32; 8];
        for lane in 0..8 {
            let m = sm[off + lane] as usize;
            dr[lane] = lut.r[m];
            dg[lane] = lut.g[m];
            db[lane] = lut.b[m];
        }
        let r_arr: &mut [f32; 8] = (&mut sr[off..off + 8]).try_into().unwrap();
        let g_arr: &mut [f32; 8] = (&mut sg[off..off + 8]).try_into().unwrap();
        let b_arr: &mut [f32; 8] = (&mut sb[off..off + 8]).try_into().unwrap();

        let mut br = f32x8::new(*r_arr).max(cr);
        let mut bg = f32x8::new(*g_arr).max(cg);
        let mut bb = f32x8::new(*b_arr).max(cb);
        if USE_CUTOFF {
            br = br.cmp_lt(cutoff_v).blend(f32x8::ZERO, br);
            bg = bg.cmp_lt(cutoff_v).blend(f32x8::ZERO, bg);
            bb = bb.cmp_lt(cutoff_v).blend(f32x8::ZERO, bb);
        }
        *r_arr = br.to_array();
        *g_arr = bg.to_array();
        *b_arr = bb.to_array();
        cr = br * f32x8::new(dr);
        cg = bg * f32x8::new(dg);
        cb = bb * f32x8::new(db);
    }

    cr = f32x8::ZERO;
    cg = f32x8::ZERO;
    cb = f32x8::ZERO;
    for s in (0..steps).rev() {
        let off = s * 8;
        let mut dr = [0.0f32; 8];
        let mut dg = [0.0f32; 8];
        let mut db = [0.0f32; 8];
        for lane in 0..8 {
            let m = sm[off + lane] as usize;
            dr[lane] = lut.r[m];
            dg[lane] = lut.g[m];
            db[lane] = lut.b[m];
        }
        let r_arr: &mut [f32; 8] = (&mut sr[off..off + 8]).try_into().unwrap();
        let g_arr: &mut [f32; 8] = (&mut sg[off..off + 8]).try_into().unwrap();
        let b_arr: &mut [f32; 8] = (&mut sb[off..off + 8]).try_into().unwrap();

        let mut br = f32x8::new(*r_arr).max(cr);
        let mut bg = f32x8::new(*g_arr).max(cg);
        let mut bb = f32x8::new(*b_arr).max(cb);
        if USE_CUTOFF {
            br = br.cmp_lt(cutoff_v).blend(f32x8::ZERO, br);
            bg = bg.cmp_lt(cutoff_v).blend(f32x8::ZERO, bg);
            bb = bb.cmp_lt(cutoff_v).blend(f32x8::ZERO, bb);
        }
        *r_arr = br.to_array();
        *g_arr = bg.to_array();
        *b_arr = bb.to_array();
        cr = br * f32x8::new(dr);
        cg = bg * f32x8::new(dg);
        cb = bb * f32x8::new(db);
    }
}

#[inline(always)]
fn dispatch_blur_strip(
    sr: &mut [f32],
    sg: &mut [f32],
    sb: &mut [f32],
    sm: &[u8],
    steps: usize,
    lut: DecayLut,
    use_cutoff: bool,
    cutoff: f32,
    use_avx2: bool,
) {
    #[cfg(all(target_arch = "x86_64", not(target_feature = "avx2")))]
    {
        if use_avx2 {
            unsafe {
                if use_cutoff {
                    blur_strip_rgb_avx2::<true>(sr, sg, sb, sm, steps, lut, cutoff);
                } else {
                    blur_strip_rgb_avx2::<false>(sr, sg, sb, sm, steps, lut, cutoff);
                }
            }
            return;
        }
    }
    let _ = use_avx2;
    if use_cutoff {
        blur_strip_rgb_in_place::<true>(sr, sg, sb, sm, steps, lut, cutoff);
    } else {
        blur_strip_rgb_in_place::<false>(sr, sg, sb, sm, steps, lut, cutoff);
    }
}

#[inline(always)]
fn pack_and_blur_v_strip(
    sx: usize,
    colors: &[Vec3],
    mask: &[u8],
    w: usize,
    h: usize,
    sr: &mut [f32],
    sg: &mut [f32],
    sb: &mut [f32],
    sm: &mut [u8],
    lut: DecayLut,
    use_cutoff: bool,
    cutoff: f32,
    use_avx2: bool,
) {
    let x_base = sx * 8;
    let lanes = (w - x_base).min(8);
    if lanes == 8 {
        for y in 0..h {
            let row_off = y * 8;
            for lane in 0..8 {
                let src = (x_base + lane) * h + y;
                let c = colors[src];
                sr[row_off + lane] = c.x;
                sg[row_off + lane] = c.y;
                sb[row_off + lane] = c.z;
                sm[row_off + lane] = mask[src].min(4);
            }
        }
    } else {
        for y in 0..h {
            let row_off = y * 8;
            for lane in 0..lanes {
                let src = (x_base + lane) * h + y;
                let c = colors[src];
                sr[row_off + lane] = c.x;
                sg[row_off + lane] = c.y;
                sb[row_off + lane] = c.z;
                sm[row_off + lane] = mask[src].min(4);
            }
            for lane in lanes..8 {
                sr[row_off + lane] = 0.0;
                sg[row_off + lane] = 0.0;
                sb[row_off + lane] = 0.0;
                sm[row_off + lane] = 0;
            }
        }
    }
    dispatch_blur_strip(sr, sg, sb, sm, h, lut, use_cutoff, cutoff, use_avx2);
}

#[inline(always)]
fn unpack_h_to_col_strip(
    sx: usize,
    out_cols: &mut [Vec3],
    h_r: &[f32],
    h_g: &[f32],
    h_b: &[f32],
    w: usize,
    h: usize,
    h_strip: usize,
) {
    let x_base = sx * 8;
    let x_lanes = (w - x_base).min(8);
    let strips_y = h.div_ceil(8);

    if x_lanes == 8 {
        let full_sy = h / 8;
        for sy in 0..full_sy {
            let h_block_base = sy * h_strip + x_base * 8;
            let mut br = [[0.0f32; 8]; 8];
            let mut bg = [[0.0f32; 8]; 8];
            let mut bb = [[0.0f32; 8]; 8];
            for r in 0..8 {
                let off = h_block_base + r * 8;
                br[r].copy_from_slice(&h_r[off..off + 8]);
                bg[r].copy_from_slice(&h_g[off..off + 8]);
                bb[r].copy_from_slice(&h_b[off..off + 8]);
            }
            let y_base = sy * 8;
            for r in 0..8 {
                let col_off = r * h + y_base;
                for c in 0..8 {
                    out_cols[col_off + c] = Vec3 {
                        x: br[r][c],
                        y: bg[r][c],
                        z: bb[r][c],
                    };
                }
            }
        }
        if full_sy < strips_y {
            let sy = full_sy;
            let y_base = sy * 8;
            let y_lanes = h - y_base;
            let h_block_base = sy * h_strip + x_base * 8;
            for r in 0..8 {
                let off = h_block_base + r * 8;
                let col_off = r * h + y_base;
                for c in 0..y_lanes {
                    out_cols[col_off + c] = Vec3 {
                        x: h_r[off + c],
                        y: h_g[off + c],
                        z: h_b[off + c],
                    };
                }
            }
        }
    } else {
        for sy in 0..strips_y {
            let y_base = sy * 8;
            let y_lanes = (h - y_base).min(8);
            let h_block_base = sy * h_strip + x_base * 8;
            for r in 0..x_lanes {
                let off = h_block_base + r * 8;
                let col_off = r * h + y_base;
                for c in 0..y_lanes {
                    out_cols[col_off + c] = Vec3 {
                        x: h_r[off + c],
                        y: h_g[off + c],
                        z: h_b[off + c],
                    };
                }
            }
        }
    }
}

/// AoSoA SIMD + Rayon implementation of LightMap.Blur (v4: fused RGB ILP,
/// in-register AVX2 8x8 transpose, 1-byte mask with `vpermps` decay LUT).
pub fn blur_aosoa_simd(
    st: &mut EngineState,
    colors: &mut [Vec3],
    mask: &[u8],
    decays: &[Vec3; 5],
    w: usize,
    h: usize,
    passes: u32,
    zero_cutoff: f32,
) {
    if w == 0 || h == 0 || passes == 0 {
        return;
    }

    let strips_x = w.div_ceil(8);
    let strips_y = h.div_ceil(8);
    let v_strip = h * 8;
    let h_strip = w * 8;
    let v_len = strips_x * v_strip;
    let h_len = strips_y * h_strip;
    st.ensure_light_capacity(v_len, h_len);

    let use_cutoff = zero_cutoff > 0.0;
    let lut = DecayLut::from_decays(decays);
    // Checked once per frame on portable x86-64 builds; folded away on compile-time AVX2 builds.
    #[cfg(all(target_arch = "x86_64", target_feature = "avx2"))]
    let use_avx2 = true;
    #[cfg(all(target_arch = "x86_64", not(target_feature = "avx2")))]
    let use_avx2 = std::is_x86_feature_detected!("avx2");
    #[cfg(not(target_arch = "x86_64"))]
    let use_avx2 = false;
    // Grids up to ~40k tiles (e.g. 160x100, 240x140) fit in L2/L3 cache and are
    // consistently faster on a single P-core without Rayon fork-join barriers.
    const PARALLEL_TILE_THRESHOLD: usize = 40_000;
    let single_threaded = st.pool.is_none() || w.saturating_mul(h) <= PARALLEL_TILE_THRESHOLD;

    let EngineState {
        pool,
        v_r,
        v_g,
        v_b,
        v_m,
        h_r,
        h_g,
        h_b,
        h_m,
        ..
    } = st;

    let v_r = &mut v_r[..v_len];
    let v_g = &mut v_g[..v_len];
    let v_b = &mut v_b[..v_len];
    let v_m = &mut v_m[..v_len];

    let h_r = &mut h_r[..h_len];
    let h_g = &mut h_g[..h_len];
    let h_b = &mut h_b[..h_len];
    let h_m = &mut h_m[..h_len];

    if single_threaded || pool.is_none() {
        // Zero Rayon fork-join overhead on 1-worker config
        for sx in 0..strips_x {
            let off = sx * v_strip;
            pack_and_blur_v_strip(
                sx,
                colors,
                mask,
                w,
                h,
                &mut v_r[off..off + v_strip],
                &mut v_g[off..off + v_strip],
                &mut v_b[off..off + v_strip],
                &mut v_m[off..off + v_strip],
                lut,
                use_cutoff,
                zero_cutoff,
                use_avx2,
            );
        }

        for sy in 0..strips_y {
            let off = sy * h_strip;
            let sr = &mut h_r[off..off + h_strip];
            let sg = &mut h_g[off..off + h_strip];
            let sb = &mut h_b[off..off + h_strip];
            let sm = &mut h_m[off..off + h_strip];
            transpose_v_to_h_strip_f32(v_r, sr, w, h, v_strip, sy, use_avx2);
            transpose_v_to_h_strip_f32(v_g, sg, w, h, v_strip, sy, use_avx2);
            transpose_v_to_h_strip_f32(v_b, sb, w, h, v_strip, sy, use_avx2);
            transpose_v_to_h_strip_u8(v_m, sm, w, h, v_strip, sy);
            dispatch_blur_strip(sr, sg, sb, sm, w, lut, use_cutoff, zero_cutoff, use_avx2);
        }

        for _ in 1..passes {
            for sx in 0..strips_x {
                let off = sx * v_strip;
                let sr = &mut v_r[off..off + v_strip];
                let sg = &mut v_g[off..off + v_strip];
                let sb = &mut v_b[off..off + v_strip];
                let sm = &v_m[off..off + v_strip];
                transpose_h_to_v_strip_f32(h_r, sr, w, h, h_strip, sx, use_avx2);
                transpose_h_to_v_strip_f32(h_g, sg, w, h, h_strip, sx, use_avx2);
                transpose_h_to_v_strip_f32(h_b, sb, w, h, h_strip, sx, use_avx2);
                dispatch_blur_strip(sr, sg, sb, sm, h, lut, use_cutoff, zero_cutoff, use_avx2);
            }

            for sy in 0..strips_y {
                let off = sy * h_strip;
                let sr = &mut h_r[off..off + h_strip];
                let sg = &mut h_g[off..off + h_strip];
                let sb = &mut h_b[off..off + h_strip];
                let sm = &h_m[off..off + h_strip];
                transpose_v_to_h_strip_f32(v_r, sr, w, h, v_strip, sy, use_avx2);
                transpose_v_to_h_strip_f32(v_g, sg, w, h, v_strip, sy, use_avx2);
                transpose_v_to_h_strip_f32(v_b, sb, w, h, v_strip, sy, use_avx2);
                dispatch_blur_strip(sr, sg, sb, sm, w, lut, use_cutoff, zero_cutoff, use_avx2);
            }
        }

        let col_strip_elems = h * 8;
        for (sx, col_chunk) in colors.chunks_mut(col_strip_elems).enumerate() {
            unpack_h_to_col_strip(sx, col_chunk, h_r, h_g, h_b, w, h, h_strip);
        }
        return;
    }

    pool.as_ref().unwrap().install(|| {
        // Stage 1 (FUSED): Pack AoS -> vertical AoSoA + Pass-0 Vertical Blur (RGB ILP + vpermps)
        v_r.par_chunks_mut(v_strip)
            .zip(v_g.par_chunks_mut(v_strip))
            .zip(v_b.par_chunks_mut(v_strip))
            .zip(v_m.par_chunks_mut(v_strip))
            .enumerate()
            .for_each(|(sx, (((sr, sg), sb), sm))| {
                pack_and_blur_v_strip(
                    sx,
                    colors,
                    mask,
                    w,
                    h,
                    sr,
                    sg,
                    sb,
                    sm,
                    lut,
                    use_cutoff,
                    zero_cutoff,
                    use_avx2,
                );
            });

        // Stage 2 (FUSED): AVX2 8x8 V->H transpose (colors + 1-byte mask) + Pass-0 Horizontal Blur
        h_r.par_chunks_mut(h_strip)
            .zip(h_g.par_chunks_mut(h_strip))
            .zip(h_b.par_chunks_mut(h_strip))
            .zip(h_m.par_chunks_mut(h_strip))
            .enumerate()
            .for_each(|(sy, (((sr, sg), sb), sm))| {
                transpose_v_to_h_strip_f32(v_r, sr, w, h, v_strip, sy, use_avx2);
                transpose_v_to_h_strip_f32(v_g, sg, w, h, v_strip, sy, use_avx2);
                transpose_v_to_h_strip_f32(v_b, sb, w, h, v_strip, sy, use_avx2);
                transpose_v_to_h_strip_u8(v_m, sm, w, h, v_strip, sy);
                dispatch_blur_strip(sr, sg, sb, sm, w, lut, use_cutoff, zero_cutoff, use_avx2);
            });

        // Subsequent passes: mask stays resident in v_m / h_m (zero mask re-transpose)
        for _ in 1..passes {
            v_r.par_chunks_mut(v_strip)
                .zip(v_g.par_chunks_mut(v_strip))
                .zip(v_b.par_chunks_mut(v_strip))
                .zip(v_m.par_chunks(v_strip))
                .enumerate()
                .for_each(|(sx, (((sr, sg), sb), sm))| {
                    transpose_h_to_v_strip_f32(h_r, sr, w, h, h_strip, sx, use_avx2);
                    transpose_h_to_v_strip_f32(h_g, sg, w, h, h_strip, sx, use_avx2);
                    transpose_h_to_v_strip_f32(h_b, sb, w, h, h_strip, sx, use_avx2);
                    dispatch_blur_strip(sr, sg, sb, sm, h, lut, use_cutoff, zero_cutoff, use_avx2);
                });

            h_r.par_chunks_mut(h_strip)
                .zip(h_g.par_chunks_mut(h_strip))
                .zip(h_b.par_chunks_mut(h_strip))
                .zip(h_m.par_chunks(h_strip))
                .enumerate()
                .for_each(|(sy, (((sr, sg), sb), sm))| {
                    transpose_v_to_h_strip_f32(v_r, sr, w, h, v_strip, sy, use_avx2);
                    transpose_v_to_h_strip_f32(v_g, sg, w, h, v_strip, sy, use_avx2);
                    transpose_v_to_h_strip_f32(v_b, sb, w, h, v_strip, sy, use_avx2);
                    dispatch_blur_strip(sr, sg, sb, sm, w, lut, use_cutoff, zero_cutoff, use_avx2);
                });
        }

        // Final parallel unpack: 8-column strip tiles from horizontal AoSoA -> column-major Vec3[]
        let col_strip_elems = h * 8;
        colors
            .par_chunks_mut(col_strip_elems)
            .enumerate()
            .for_each(|(sx, col_chunk)| {
                unpack_h_to_col_strip(sx, col_chunk, h_r, h_g, h_b, w, h, h_strip);
            });
    });
}

/// Scalar reference implementation used by parity tests to verify `blur_aosoa_simd`.
pub fn blur_scalar_reference(
    colors: &mut [Vec3],
    mask: &[u8],
    decays: &[Vec3; 5],
    w: usize,
    h: usize,
    passes: u32,
    zero_cutoff: f32,
) {
    #[inline]
    fn step_val(curr: f32, carry: f32, decay: f32, zero_cutoff: f32) -> (f32, f32) {
        let mut blended = curr.max(carry);
        if zero_cutoff > 0.0 && blended < zero_cutoff {
            blended = 0.0;
        }
        (blended, blended * decay)
    }

    for _ in 0..passes {
        for x in 0..w {
            let col = x * h;
            let (mut cr, mut cg, mut cb) = (0.0f32, 0.0f32, 0.0f32);
            for y in 0..h {
                let idx = col + y;
                let d = decays[(mask[idx] as usize).min(4)];
                let c = &mut colors[idx];
                (c.x, cr) = step_val(c.x, cr, d.x, zero_cutoff);
                (c.y, cg) = step_val(c.y, cg, d.y, zero_cutoff);
                (c.z, cb) = step_val(c.z, cb, d.z, zero_cutoff);
            }
            (cr, cg, cb) = (0.0, 0.0, 0.0);
            for y in (0..h).rev() {
                let idx = col + y;
                let d = decays[(mask[idx] as usize).min(4)];
                let c = &mut colors[idx];
                (c.x, cr) = step_val(c.x, cr, d.x, zero_cutoff);
                (c.y, cg) = step_val(c.y, cg, d.y, zero_cutoff);
                (c.z, cb) = step_val(c.z, cb, d.z, zero_cutoff);
            }
        }

        for y in 0..h {
            let (mut cr, mut cg, mut cb) = (0.0f32, 0.0f32, 0.0f32);
            for x in 0..w {
                let idx = x * h + y;
                let d = decays[(mask[idx] as usize).min(4)];
                let c = &mut colors[idx];
                (c.x, cr) = step_val(c.x, cr, d.x, zero_cutoff);
                (c.y, cg) = step_val(c.y, cg, d.y, zero_cutoff);
                (c.z, cb) = step_val(c.z, cb, d.z, zero_cutoff);
            }
            (cr, cg, cb) = (0.0, 0.0, 0.0);
            for x in (0..w).rev() {
                let idx = x * h + y;
                let d = decays[(mask[idx] as usize).min(4)];
                let c = &mut colors[idx];
                (c.x, cr) = step_val(c.x, cr, d.x, zero_cutoff);
                (c.y, cg) = step_val(c.y, cg, d.y, zero_cutoff);
                (c.z, cb) = step_val(c.z, cb, d.z, zero_cutoff);
            }
        }
    }
}
