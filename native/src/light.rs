#![allow(clippy::needless_range_loop, clippy::too_many_arguments)]

use rayon::prelude::*;

use crate::state::EngineState;
use crate::Vec3;

#[cfg(not(any(
    all(target_arch = "x86_64", target_feature = "avx2"),
    all(target_arch = "aarch64", target_endian = "little")
)))]
use wide::{f32x8, CmpLt};

/// Portable fallback 8x8 f32 matrix transpose.
#[cfg(not(any(
    all(target_arch = "x86_64", target_feature = "avx2"),
    all(target_arch = "aarch64", target_endian = "little")
)))]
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

/// In-register AVX2 8x8 f32 matrix transpose (24 vector shuffle/unpack/permute ops).
/// Used both on compile-time AVX2 builds and via runtime `is_x86_feature_detected!("avx2")`
/// dispatch on portable `x86-64` builds.
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn transpose_8x8_regs_avx2(
    r0: core::arch::x86_64::__m256,
    r1: core::arch::x86_64::__m256,
    r2: core::arch::x86_64::__m256,
    r3: core::arch::x86_64::__m256,
    r4: core::arch::x86_64::__m256,
    r5: core::arch::x86_64::__m256,
    r6: core::arch::x86_64::__m256,
    r7: core::arch::x86_64::__m256,
) -> [core::arch::x86_64::__m256; 8] {
    use core::arch::x86_64::*;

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

    [
        _mm256_permute2f128_ps::<0x20>(tt0, tt4),
        _mm256_permute2f128_ps::<0x20>(tt1, tt5),
        _mm256_permute2f128_ps::<0x20>(tt2, tt6),
        _mm256_permute2f128_ps::<0x20>(tt3, tt7),
        _mm256_permute2f128_ps::<0x31>(tt0, tt4),
        _mm256_permute2f128_ps::<0x31>(tt1, tt5),
        _mm256_permute2f128_ps::<0x31>(tt2, tt6),
        _mm256_permute2f128_ps::<0x31>(tt3, tt7),
    ]
}

/// Portable fallback 8x8 byte transpose (used for packed LightMaskMode indices).
#[cfg(not(any(
    all(target_arch = "x86_64", target_feature = "sse2"),
    target_arch = "aarch64"
)))]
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

/// In-register ARM64 NEON 8x8 byte matrix transpose (12 vector zip ops for 64 bytes).
#[cfg(target_arch = "aarch64")]
#[inline(always)]
fn transpose_8x8_u8(src: &[[u8; 8]; 8]) -> [[u8; 8]; 8] {
    use core::arch::aarch64::*;
    unsafe {
        let r0 = vld1_u8(src[0].as_ptr());
        let r1 = vld1_u8(src[1].as_ptr());
        let r2 = vld1_u8(src[2].as_ptr());
        let r3 = vld1_u8(src[3].as_ptr());
        let r4 = vld1_u8(src[4].as_ptr());
        let r5 = vld1_u8(src[5].as_ptr());
        let r6 = vld1_u8(src[6].as_ptr());
        let r7 = vld1_u8(src[7].as_ptr());

        let a01_lo = vreinterpret_u16_u8(vzip1_u8(r0, r1));
        let a01_hi = vreinterpret_u16_u8(vzip2_u8(r0, r1));
        let a23_lo = vreinterpret_u16_u8(vzip1_u8(r2, r3));
        let a23_hi = vreinterpret_u16_u8(vzip2_u8(r2, r3));
        let a45_lo = vreinterpret_u16_u8(vzip1_u8(r4, r5));
        let a45_hi = vreinterpret_u16_u8(vzip2_u8(r4, r5));
        let a67_lo = vreinterpret_u16_u8(vzip1_u8(r6, r7));
        let a67_hi = vreinterpret_u16_u8(vzip2_u8(r6, r7));

        let b01 = vreinterpret_u32_u16(vzip1_u16(a01_lo, a23_lo));
        let b23 = vreinterpret_u32_u16(vzip2_u16(a01_lo, a23_lo));
        let b45 = vreinterpret_u32_u16(vzip1_u16(a01_hi, a23_hi));
        let b67 = vreinterpret_u32_u16(vzip2_u16(a01_hi, a23_hi));

        let c01 = vreinterpret_u32_u16(vzip1_u16(a45_lo, a67_lo));
        let c23 = vreinterpret_u32_u16(vzip2_u16(a45_lo, a67_lo));
        let c45 = vreinterpret_u32_u16(vzip1_u16(a45_hi, a67_hi));
        let c67 = vreinterpret_u32_u16(vzip2_u16(a45_hi, a67_hi));

        let mut dst = [[0u8; 8]; 8];
        vst1_u8(dst[0].as_mut_ptr(), vreinterpret_u8_u32(vzip1_u32(b01, c01)));
        vst1_u8(dst[1].as_mut_ptr(), vreinterpret_u8_u32(vzip2_u32(b01, c01)));
        vst1_u8(dst[2].as_mut_ptr(), vreinterpret_u8_u32(vzip1_u32(b23, c23)));
        vst1_u8(dst[3].as_mut_ptr(), vreinterpret_u8_u32(vzip2_u32(b23, c23)));
        vst1_u8(dst[4].as_mut_ptr(), vreinterpret_u8_u32(vzip1_u32(b45, c45)));
        vst1_u8(dst[5].as_mut_ptr(), vreinterpret_u8_u32(vzip2_u32(b45, c45)));
        vst1_u8(dst[6].as_mut_ptr(), vreinterpret_u8_u32(vzip1_u32(b67, c67)));
        vst1_u8(dst[7].as_mut_ptr(), vreinterpret_u8_u32(vzip2_u32(b67, c67)));
        dst
    }
}

/// In-register ARM64 NEON 4x4 f32 matrix transpose (8 vector ops).
#[cfg(all(target_arch = "aarch64", target_endian = "little"))]
#[inline(always)]
unsafe fn transpose_4x4_neon(
    r0: core::arch::aarch64::float32x4_t,
    r1: core::arch::aarch64::float32x4_t,
    r2: core::arch::aarch64::float32x4_t,
    r3: core::arch::aarch64::float32x4_t,
) -> [core::arch::aarch64::float32x4_t; 4] {
    use core::arch::aarch64::*;
    let t0 = vtrn1q_f32(r0, r1);
    let t1 = vtrn2q_f32(r0, r1);
    let t2 = vtrn1q_f32(r2, r3);
    let t3 = vtrn2q_f32(r2, r3);
    [
        vcombine_f32(vget_low_f32(t0), vget_low_f32(t2)),
        vcombine_f32(vget_low_f32(t1), vget_low_f32(t3)),
        vcombine_f32(vget_high_f32(t0), vget_high_f32(t2)),
        vcombine_f32(vget_high_f32(t1), vget_high_f32(t3)),
    ]
}

/// Pointer-direct ARM64 NEON V->H strip transpose (zero stack block copies).
#[cfg(all(target_arch = "aarch64", target_endian = "little"))]
unsafe fn transpose_v_to_h_strip_f32_neon(
    v: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    v_strip: usize,
    sy: usize,
) {
    use core::arch::aarch64::*;

    let y_base = sy * 8;
    if w == 0 || h == 0 || y_base >= h {
        return;
    }
    let y_lanes = (h - y_base).min(8);
    let strips_x = w.div_ceil(8);
    let v_req = (strips_x - 1)
        .checked_mul(v_strip)
        .and_then(|o| o.checked_add((y_base + y_lanes).checked_mul(8)?))
        .expect("v transpose index overflow");
    let h_req = w.checked_mul(8).expect("h transpose index overflow");
    assert!(v.len() >= v_req && dst_strip.len() >= h_req);

    let vp = v.as_ptr();
    let dp = dst_strip.as_mut_ptr();

    if y_lanes == 8 {
        let full_sx = w / 8;
        for sx in 0..full_sx {
            let vb = vp.add(sx * v_strip + y_base * 8);
            let tl = transpose_4x4_neon(
                vld1q_f32(vb),
                vld1q_f32(vb.add(8)),
                vld1q_f32(vb.add(16)),
                vld1q_f32(vb.add(24)),
            );
            let bl = transpose_4x4_neon(
                vld1q_f32(vb.add(32)),
                vld1q_f32(vb.add(40)),
                vld1q_f32(vb.add(48)),
                vld1q_f32(vb.add(56)),
            );
            let tr = transpose_4x4_neon(
                vld1q_f32(vb.add(4)),
                vld1q_f32(vb.add(12)),
                vld1q_f32(vb.add(20)),
                vld1q_f32(vb.add(28)),
            );
            let br = transpose_4x4_neon(
                vld1q_f32(vb.add(36)),
                vld1q_f32(vb.add(44)),
                vld1q_f32(vb.add(52)),
                vld1q_f32(vb.add(60)),
            );
            let db = dp.add(sx * 64);
            for c in 0..4 {
                vst1q_f32(db.add(c * 8), tl[c]);
                vst1q_f32(db.add(c * 8 + 4), bl[c]);
                vst1q_f32(db.add((c + 4) * 8), tr[c]);
                vst1q_f32(db.add((c + 4) * 8 + 4), br[c]);
            }
        }
        if full_sx < strips_x {
            let sx = full_sx;
            let vb = vp.add(sx * v_strip + y_base * 8);
            let tl = transpose_4x4_neon(
                vld1q_f32(vb),
                vld1q_f32(vb.add(8)),
                vld1q_f32(vb.add(16)),
                vld1q_f32(vb.add(24)),
            );
            let bl = transpose_4x4_neon(
                vld1q_f32(vb.add(32)),
                vld1q_f32(vb.add(40)),
                vld1q_f32(vb.add(48)),
                vld1q_f32(vb.add(56)),
            );
            let tr = transpose_4x4_neon(
                vld1q_f32(vb.add(4)),
                vld1q_f32(vb.add(12)),
                vld1q_f32(vb.add(20)),
                vld1q_f32(vb.add(28)),
            );
            let br = transpose_4x4_neon(
                vld1q_f32(vb.add(36)),
                vld1q_f32(vb.add(44)),
                vld1q_f32(vb.add(52)),
                vld1q_f32(vb.add(60)),
            );
            let db = dp.add(sx * 64);
            let x_lanes = w - sx * 8;
            for c in 0..x_lanes.min(4) {
                vst1q_f32(db.add(c * 8), tl[c]);
                vst1q_f32(db.add(c * 8 + 4), bl[c]);
            }
            for c in 4..x_lanes {
                vst1q_f32(db.add(c * 8), tr[c - 4]);
                vst1q_f32(db.add(c * 8 + 4), br[c - 4]);
            }
        }
    } else {
        let zero = vdupq_n_f32(0.0);
        for sx in 0..strips_x {
            let vb = vp.add(sx * v_strip + y_base * 8);
            let load_lo = |r: usize| if r < y_lanes { vld1q_f32(vb.add(r * 8)) } else { zero };
            let load_hi = |r: usize| if r < y_lanes { vld1q_f32(vb.add(r * 8 + 4)) } else { zero };
            let tl = transpose_4x4_neon(load_lo(0), load_lo(1), load_lo(2), load_lo(3));
            let bl = transpose_4x4_neon(load_lo(4), load_lo(5), load_lo(6), load_lo(7));
            let tr = transpose_4x4_neon(load_hi(0), load_hi(1), load_hi(2), load_hi(3));
            let br = transpose_4x4_neon(load_hi(4), load_hi(5), load_hi(6), load_hi(7));
            let db = dp.add(sx * 64);
            let x_lanes = (w - sx * 8).min(8);
            for c in 0..x_lanes.min(4) {
                vst1q_f32(db.add(c * 8), tl[c]);
                vst1q_f32(db.add(c * 8 + 4), bl[c]);
            }
            for c in 4..x_lanes {
                vst1q_f32(db.add(c * 8), tr[c - 4]);
                vst1q_f32(db.add(c * 8 + 4), br[c - 4]);
            }
        }
    }
}

/// Pointer-direct ARM64 NEON H->V strip transpose (zero stack block copies).
#[cfg(all(target_arch = "aarch64", target_endian = "little"))]
unsafe fn transpose_h_to_v_strip_f32_neon(
    h_buf: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    h_strip: usize,
    sx: usize,
) {
    use core::arch::aarch64::*;

    let x_base = sx * 8;
    if w == 0 || h == 0 || x_base >= w {
        return;
    }
    let x_lanes = (w - x_base).min(8);
    let strips_y = h.div_ceil(8);
    let h_req = (strips_y - 1)
        .checked_mul(h_strip)
        .and_then(|o| o.checked_add((x_base + x_lanes).checked_mul(8)?))
        .expect("h transpose index overflow");
    let v_req = h.checked_mul(8).expect("v transpose index overflow");
    assert!(h_buf.len() >= h_req && dst_strip.len() >= v_req);

    let hp = h_buf.as_ptr();
    let dp = dst_strip.as_mut_ptr();

    if x_lanes == 8 {
        let full_sy = h / 8;
        for sy in 0..full_sy {
            let hb = hp.add(sy * h_strip + x_base * 8);
            let tl = transpose_4x4_neon(
                vld1q_f32(hb),
                vld1q_f32(hb.add(8)),
                vld1q_f32(hb.add(16)),
                vld1q_f32(hb.add(24)),
            );
            let bl = transpose_4x4_neon(
                vld1q_f32(hb.add(32)),
                vld1q_f32(hb.add(40)),
                vld1q_f32(hb.add(48)),
                vld1q_f32(hb.add(56)),
            );
            let tr = transpose_4x4_neon(
                vld1q_f32(hb.add(4)),
                vld1q_f32(hb.add(12)),
                vld1q_f32(hb.add(20)),
                vld1q_f32(hb.add(28)),
            );
            let br = transpose_4x4_neon(
                vld1q_f32(hb.add(36)),
                vld1q_f32(hb.add(44)),
                vld1q_f32(hb.add(52)),
                vld1q_f32(hb.add(60)),
            );
            let db = dp.add(sy * 64);
            for c in 0..4 {
                vst1q_f32(db.add(c * 8), tl[c]);
                vst1q_f32(db.add(c * 8 + 4), bl[c]);
                vst1q_f32(db.add((c + 4) * 8), tr[c]);
                vst1q_f32(db.add((c + 4) * 8 + 4), br[c]);
            }
        }
        if full_sy < strips_y {
            let sy = full_sy;
            let hb = hp.add(sy * h_strip + x_base * 8);
            let tl = transpose_4x4_neon(
                vld1q_f32(hb),
                vld1q_f32(hb.add(8)),
                vld1q_f32(hb.add(16)),
                vld1q_f32(hb.add(24)),
            );
            let bl = transpose_4x4_neon(
                vld1q_f32(hb.add(32)),
                vld1q_f32(hb.add(40)),
                vld1q_f32(hb.add(48)),
                vld1q_f32(hb.add(56)),
            );
            let tr = transpose_4x4_neon(
                vld1q_f32(hb.add(4)),
                vld1q_f32(hb.add(12)),
                vld1q_f32(hb.add(20)),
                vld1q_f32(hb.add(28)),
            );
            let br = transpose_4x4_neon(
                vld1q_f32(hb.add(36)),
                vld1q_f32(hb.add(44)),
                vld1q_f32(hb.add(52)),
                vld1q_f32(hb.add(60)),
            );
            let db = dp.add(sy * 64);
            let y_lanes = h - sy * 8;
            for c in 0..y_lanes.min(4) {
                vst1q_f32(db.add(c * 8), tl[c]);
                vst1q_f32(db.add(c * 8 + 4), bl[c]);
            }
            for c in 4..y_lanes {
                vst1q_f32(db.add(c * 8), tr[c - 4]);
                vst1q_f32(db.add(c * 8 + 4), br[c - 4]);
            }
        }
    } else {
        let zero = vdupq_n_f32(0.0);
        for sy in 0..strips_y {
            let hb = hp.add(sy * h_strip + x_base * 8);
            let load_lo = |r: usize| if r < x_lanes { vld1q_f32(hb.add(r * 8)) } else { zero };
            let load_hi = |r: usize| if r < x_lanes { vld1q_f32(hb.add(r * 8 + 4)) } else { zero };
            let tl = transpose_4x4_neon(load_lo(0), load_lo(1), load_lo(2), load_lo(3));
            let bl = transpose_4x4_neon(load_lo(4), load_lo(5), load_lo(6), load_lo(7));
            let tr = transpose_4x4_neon(load_hi(0), load_hi(1), load_hi(2), load_hi(3));
            let br = transpose_4x4_neon(load_hi(4), load_hi(5), load_hi(6), load_hi(7));
            let db = dp.add(sy * 64);
            let y_lanes = (h - sy * 8).min(8);
            for c in 0..y_lanes.min(4) {
                vst1q_f32(db.add(c * 8), tl[c]);
                vst1q_f32(db.add(c * 8 + 4), bl[c]);
            }
            for c in 4..y_lanes {
                vst1q_f32(db.add(c * 8), tr[c - 4]);
                vst1q_f32(db.add(c * 8 + 4), br[c - 4]);
            }
        }
    }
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
#[cfg(not(any(
    all(target_arch = "x86_64", target_feature = "avx2"),
    all(target_arch = "aarch64", target_endian = "little")
)))]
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

/// Pointer-direct AVX2 V->H strip transpose (zero stack block copies).
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn transpose_v_to_h_strip_f32_avx2(
    v: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    v_strip: usize,
    sy: usize,
) {
    use core::arch::x86_64::*;

    let y_base = sy * 8;
    if w == 0 || h == 0 || y_base >= h {
        return;
    }
    let y_lanes = (h - y_base).min(8);
    let strips_x = w.div_ceil(8);
    let v_req = (strips_x - 1)
        .checked_mul(v_strip)
        .and_then(|o| o.checked_add((y_base + y_lanes).checked_mul(8)?))
        .expect("v transpose index overflow");
    let h_req = w.checked_mul(8).expect("h transpose index overflow");
    assert!(v.len() >= v_req && dst_strip.len() >= h_req);

    let vp = v.as_ptr();
    let dp = dst_strip.as_mut_ptr();

    if y_lanes == 8 {
        let full_sx = w / 8;
        for sx in 0..full_sx {
            let vb = vp.add(sx * v_strip + y_base * 8);
            let cols = transpose_8x8_regs_avx2(
                _mm256_loadu_ps(vb),
                _mm256_loadu_ps(vb.add(8)),
                _mm256_loadu_ps(vb.add(16)),
                _mm256_loadu_ps(vb.add(24)),
                _mm256_loadu_ps(vb.add(32)),
                _mm256_loadu_ps(vb.add(40)),
                _mm256_loadu_ps(vb.add(48)),
                _mm256_loadu_ps(vb.add(56)),
            );
            let db = dp.add(sx * 64);
            _mm256_storeu_ps(db, cols[0]);
            _mm256_storeu_ps(db.add(8), cols[1]);
            _mm256_storeu_ps(db.add(16), cols[2]);
            _mm256_storeu_ps(db.add(24), cols[3]);
            _mm256_storeu_ps(db.add(32), cols[4]);
            _mm256_storeu_ps(db.add(40), cols[5]);
            _mm256_storeu_ps(db.add(48), cols[6]);
            _mm256_storeu_ps(db.add(56), cols[7]);
        }
        if full_sx < strips_x {
            let sx = full_sx;
            let vb = vp.add(sx * v_strip + y_base * 8);
            let cols = transpose_8x8_regs_avx2(
                _mm256_loadu_ps(vb),
                _mm256_loadu_ps(vb.add(8)),
                _mm256_loadu_ps(vb.add(16)),
                _mm256_loadu_ps(vb.add(24)),
                _mm256_loadu_ps(vb.add(32)),
                _mm256_loadu_ps(vb.add(40)),
                _mm256_loadu_ps(vb.add(48)),
                _mm256_loadu_ps(vb.add(56)),
            );
            let db = dp.add(sx * 64);
            let x_lanes = w - sx * 8;
            for (c, &col) in cols.iter().enumerate().take(x_lanes) {
                _mm256_storeu_ps(db.add(c * 8), col);
            }
        }
    } else {
        let zero = _mm256_setzero_ps();
        for sx in 0..strips_x {
            let vb = vp.add(sx * v_strip + y_base * 8);
            let load_row = |r: usize| {
                if r < y_lanes {
                    _mm256_loadu_ps(vb.add(r * 8))
                } else {
                    zero
                }
            };
            let cols = transpose_8x8_regs_avx2(
                load_row(0),
                load_row(1),
                load_row(2),
                load_row(3),
                load_row(4),
                load_row(5),
                load_row(6),
                load_row(7),
            );
            let db = dp.add(sx * 64);
            let x_lanes = (w - sx * 8).min(8);
            for (c, &col) in cols.iter().enumerate().take(x_lanes) {
                _mm256_storeu_ps(db.add(c * 8), col);
            }
        }
    }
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
    #[cfg(target_arch = "x86_64")]
    if use_avx2 {
        unsafe { transpose_v_to_h_strip_f32_avx2(v, dst_strip, w, h, v_strip, sy) };
        return;
    }
    #[cfg(all(target_arch = "aarch64", target_endian = "little"))]
    {
        let _ = use_avx2;
        unsafe { transpose_v_to_h_strip_f32_neon(v, dst_strip, w, h, v_strip, sy) };
    }
    #[cfg(not(any(
        all(target_arch = "x86_64", target_feature = "avx2"),
        all(target_arch = "aarch64", target_endian = "little")
    )))]
    {
        let _ = use_avx2;
        transpose_v_to_h_strip_f32_with(v, dst_strip, w, h, v_strip, sy, transpose_8x8_f32);
    }
}

/// Copies an 8-column strip from horizontal AoSoA (`h_buf`) into vertical AoSoA (`dst_strip`).
#[cfg(not(any(
    all(target_arch = "x86_64", target_feature = "avx2"),
    all(target_arch = "aarch64", target_endian = "little")
)))]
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

/// Pointer-direct AVX2 H->V strip transpose (zero stack block copies).
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn transpose_h_to_v_strip_f32_avx2(
    h_buf: &[f32],
    dst_strip: &mut [f32],
    w: usize,
    h: usize,
    h_strip: usize,
    sx: usize,
) {
    use core::arch::x86_64::*;

    let x_base = sx * 8;
    if w == 0 || h == 0 || x_base >= w {
        return;
    }
    let x_lanes = (w - x_base).min(8);
    let strips_y = h.div_ceil(8);
    let h_req = (strips_y - 1)
        .checked_mul(h_strip)
        .and_then(|o| o.checked_add((x_base + x_lanes).checked_mul(8)?))
        .expect("h transpose index overflow");
    let v_req = h.checked_mul(8).expect("v transpose index overflow");
    assert!(h_buf.len() >= h_req && dst_strip.len() >= v_req);

    let hp = h_buf.as_ptr();
    let dp = dst_strip.as_mut_ptr();

    if x_lanes == 8 {
        let full_sy = h / 8;
        for sy in 0..full_sy {
            let hb = hp.add(sy * h_strip + x_base * 8);
            let cols = transpose_8x8_regs_avx2(
                _mm256_loadu_ps(hb),
                _mm256_loadu_ps(hb.add(8)),
                _mm256_loadu_ps(hb.add(16)),
                _mm256_loadu_ps(hb.add(24)),
                _mm256_loadu_ps(hb.add(32)),
                _mm256_loadu_ps(hb.add(40)),
                _mm256_loadu_ps(hb.add(48)),
                _mm256_loadu_ps(hb.add(56)),
            );
            let db = dp.add(sy * 64);
            _mm256_storeu_ps(db, cols[0]);
            _mm256_storeu_ps(db.add(8), cols[1]);
            _mm256_storeu_ps(db.add(16), cols[2]);
            _mm256_storeu_ps(db.add(24), cols[3]);
            _mm256_storeu_ps(db.add(32), cols[4]);
            _mm256_storeu_ps(db.add(40), cols[5]);
            _mm256_storeu_ps(db.add(48), cols[6]);
            _mm256_storeu_ps(db.add(56), cols[7]);
        }
        if full_sy < strips_y {
            let sy = full_sy;
            let hb = hp.add(sy * h_strip + x_base * 8);
            let cols = transpose_8x8_regs_avx2(
                _mm256_loadu_ps(hb),
                _mm256_loadu_ps(hb.add(8)),
                _mm256_loadu_ps(hb.add(16)),
                _mm256_loadu_ps(hb.add(24)),
                _mm256_loadu_ps(hb.add(32)),
                _mm256_loadu_ps(hb.add(40)),
                _mm256_loadu_ps(hb.add(48)),
                _mm256_loadu_ps(hb.add(56)),
            );
            let db = dp.add(sy * 64);
            let y_lanes = h - sy * 8;
            for (c, &col) in cols.iter().enumerate().take(y_lanes) {
                _mm256_storeu_ps(db.add(c * 8), col);
            }
        }
    } else {
        let zero = _mm256_setzero_ps();
        for sy in 0..strips_y {
            let hb = hp.add(sy * h_strip + x_base * 8);
            let load_row = |r: usize| {
                if r < x_lanes {
                    _mm256_loadu_ps(hb.add(r * 8))
                } else {
                    zero
                }
            };
            let cols = transpose_8x8_regs_avx2(
                load_row(0),
                load_row(1),
                load_row(2),
                load_row(3),
                load_row(4),
                load_row(5),
                load_row(6),
                load_row(7),
            );
            let db = dp.add(sy * 64);
            let y_lanes = (h - sy * 8).min(8);
            for (c, &col) in cols.iter().enumerate().take(y_lanes) {
                _mm256_storeu_ps(db.add(c * 8), col);
            }
        }
    }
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
    #[cfg(target_arch = "x86_64")]
    if use_avx2 {
        unsafe { transpose_h_to_v_strip_f32_avx2(h_buf, dst_strip, w, h, h_strip, sx) };
        return;
    }
    #[cfg(all(target_arch = "aarch64", target_endian = "little"))]
    {
        let _ = use_avx2;
        unsafe { transpose_h_to_v_strip_f32_neon(h_buf, dst_strip, w, h, h_strip, sx) };
    }
    #[cfg(not(any(
        all(target_arch = "x86_64", target_feature = "avx2"),
        all(target_arch = "aarch64", target_endian = "little")
    )))]
    {
        let _ = use_avx2;
        transpose_h_to_v_strip_f32_with(h_buf, dst_strip, w, h, h_strip, sx, transpose_8x8_f32);
    }
}

/// Copies an 8-row strip of packed `u8` mask indices from vertical to horizontal AoSoA.
/// Returns `true` iff any valid tile in the strip has mode >= 2 (Water=2, Honey=3, CrackedBricks=4).
#[inline(always)]
fn transpose_v_to_h_strip_u8(
    v: &[u8],
    dst_strip: &mut [u8],
    w: usize,
    h: usize,
    v_strip: usize,
    sy: usize,
) -> bool {
    let y_base = sy * 8;
    let y_lanes = (h - y_base).min(8);
    let strips_x = w.div_ceil(8);
    let mut or_u64 = 0u64;

    for sx in 0..strips_x {
        let v_block_base = sx * v_strip + y_base * 8;
        let mut block = [[0u8; 8]; 8];
        for r in 0..y_lanes {
            let off = v_block_base + r * 8;
            block[r].copy_from_slice(&v[off..off + 8]);
            or_u64 |= u64::from_ne_bytes(block[r]);
        }
        let t = transpose_8x8_u8(&block);
        let x_base = sx * 8;
        let x_lanes = (w - x_base).min(8);
        for c in 0..x_lanes {
            let h_off = (x_base + c) * 8;
            dst_strip[h_off..h_off + 8].copy_from_slice(&t[c]);
        }
    }
    // Packed masks are clamped to 0..=4; any bit above bit 0 means Water(2), Honey(3), or CrackedBricks(4).
    (or_u64 & 0xFEFE_FEFE_FEFE_FEFE) != 0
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
    let n = steps.checked_mul(8).expect("strip size overflow");
    assert!(sr.len() >= n && sg.len() >= n && sb.len() >= n && sm.len() >= n);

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

/// Fast-path RGB forward + backward propagation for achromatic strips (only Air=0 and Solid=1).
/// Computes a single decay vector via sign-bit blend (`vpslld` + `vblendvps`) instead of 3x `vpermps`
/// while preserving bit-exact semantics with `blur_strip_rgb_avx2`.
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn blur_strip_achromatic_avx2<const USE_CUTOFF: bool>(
    sr: &mut [f32],
    sg: &mut [f32],
    sb: &mut [f32],
    sm: &[u8],
    steps: usize,
    air_decay: f32,
    solid_decay: f32,
    cutoff: f32,
) {
    use core::arch::x86_64::*;
    let n = steps.checked_mul(8).expect("strip len overflow");
    assert!(sr.len() >= n && sg.len() >= n && sb.len() >= n && sm.len() >= n);

    let air_v = _mm256_set1_ps(air_decay);
    let solid_v = _mm256_set1_ps(solid_decay);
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
        let m_i32 = _mm256_cvtepu8_epi32(_mm_loadl_epi64(pm.add(off) as *const __m128i));
        let sign = _mm256_slli_epi32::<31>(m_i32);
        let d = _mm256_blendv_ps(air_v, solid_v, _mm256_castsi256_ps(sign));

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

        cr = _mm256_mul_ps(br, d);
        cg = _mm256_mul_ps(bg, d);
        cb = _mm256_mul_ps(bb, d);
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
        let m_i32 = _mm256_cvtepu8_epi32(_mm_loadl_epi64(pm.add(off) as *const __m128i));
        let sign = _mm256_slli_epi32::<31>(m_i32);
        let d = _mm256_blendv_ps(air_v, solid_v, _mm256_castsi256_ps(sign));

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

        cr = _mm256_mul_ps(br, d);
        cg = _mm256_mul_ps(bg, d);
        cb = _mm256_mul_ps(bb, d);
    }
}

/// Fused RGB forward + backward propagation on a single 8-lane AoSoA strip (ARM64 NEON).
/// Uses IEEE-754 `vmaxnmq_f32` for bit-exact parity with `f32::max` and in-register `vqtbl2q_u8`
/// table lookup (3x ILP across R/G/B, zero memory gathers).
#[cfg(all(target_arch = "aarch64", target_endian = "little"))]
unsafe fn blur_strip_rgb_neon<const USE_CUTOFF: bool>(
    sr: &mut [f32],
    sg: &mut [f32],
    sb: &mut [f32],
    sm: &[u8],
    steps: usize,
    lut: DecayLut,
    cutoff: f32,
) {
    use core::arch::aarch64::*;
    let n = steps.checked_mul(8).expect("strip size overflow");
    assert!(sr.len() >= n && sg.len() >= n && sb.len() >= n && sm.len() >= n);

    let load_tbl = |arr: &[f32; 8]| -> uint8x16x2_t {
        let p = arr.as_ptr() as *const u8;
        uint8x16x2_t(vld1q_u8(p), vld1q_u8(p.add(16)))
    };
    let lut_r = load_tbl(&lut.r);
    let lut_g = load_tbl(&lut.g);
    let lut_b = load_tbl(&lut.b);
    let rep_byte = vdupq_n_u32(0x0101_0101);
    let lane_ramp = vdupq_n_u32(0x0302_0100);
    let cutoff_v = vdupq_n_f32(cutoff);
    let zero_v = vdupq_n_f32(0.0);

    let pr = sr.as_mut_ptr();
    let pg = sg.as_mut_ptr();
    let pb = sb.as_mut_ptr();
    let pm = sm.as_ptr();

    // Forward sweep: 0 .. steps
    let (mut cr0, mut cr1) = (zero_v, zero_v);
    let (mut cg0, mut cg1) = (zero_v, zero_v);
    let (mut cb0, mut cb1) = (zero_v, zero_v);
    let mut off = 0usize;
    while off < n {
        let m16 = vmovl_u8(vld1_u8(pm.add(off)));
        let idx0 = vreinterpretq_u8_u32(vaddq_u32(
            vmulq_u32(vshlq_n_u32::<2>(vmovl_u16(vget_low_u16(m16))), rep_byte),
            lane_ramp,
        ));
        let idx1 = vreinterpretq_u8_u32(vaddq_u32(
            vmulq_u32(vshlq_n_u32::<2>(vmovl_u16(vget_high_u16(m16))), rep_byte),
            lane_ramp,
        ));

        let dr0 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_r, idx0));
        let dr1 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_r, idx1));
        let dg0 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_g, idx0));
        let dg1 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_g, idx1));
        let db0 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_b, idx0));
        let db1 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_b, idx1));

        let mut br0 = vmaxnmq_f32(vld1q_f32(pr.add(off)), cr0);
        let mut br1 = vmaxnmq_f32(vld1q_f32(pr.add(off + 4)), cr1);
        let mut bg0 = vmaxnmq_f32(vld1q_f32(pg.add(off)), cg0);
        let mut bg1 = vmaxnmq_f32(vld1q_f32(pg.add(off + 4)), cg1);
        let mut bb0 = vmaxnmq_f32(vld1q_f32(pb.add(off)), cb0);
        let mut bb1 = vmaxnmq_f32(vld1q_f32(pb.add(off + 4)), cb1);

        if USE_CUTOFF {
            br0 = vbslq_f32(vcltq_f32(br0, cutoff_v), zero_v, br0);
            br1 = vbslq_f32(vcltq_f32(br1, cutoff_v), zero_v, br1);
            bg0 = vbslq_f32(vcltq_f32(bg0, cutoff_v), zero_v, bg0);
            bg1 = vbslq_f32(vcltq_f32(bg1, cutoff_v), zero_v, bg1);
            bb0 = vbslq_f32(vcltq_f32(bb0, cutoff_v), zero_v, bb0);
            bb1 = vbslq_f32(vcltq_f32(bb1, cutoff_v), zero_v, bb1);
        }

        vst1q_f32(pr.add(off), br0);
        vst1q_f32(pr.add(off + 4), br1);
        vst1q_f32(pg.add(off), bg0);
        vst1q_f32(pg.add(off + 4), bg1);
        vst1q_f32(pb.add(off), bb0);
        vst1q_f32(pb.add(off + 4), bb1);

        cr0 = vmulq_f32(br0, dr0);
        cr1 = vmulq_f32(br1, dr1);
        cg0 = vmulq_f32(bg0, dg0);
        cg1 = vmulq_f32(bg1, dg1);
        cb0 = vmulq_f32(bb0, db0);
        cb1 = vmulq_f32(bb1, db1);
        off += 8;
    }

    // Backward sweep: steps - 1 ..= 0
    (cr0, cr1) = (zero_v, zero_v);
    (cg0, cg1) = (zero_v, zero_v);
    (cb0, cb1) = (zero_v, zero_v);
    let mut s = steps;
    while s > 0 {
        s -= 1;
        let off = s * 8;
        let m16 = vmovl_u8(vld1_u8(pm.add(off)));
        let idx0 = vreinterpretq_u8_u32(vaddq_u32(
            vmulq_u32(vshlq_n_u32::<2>(vmovl_u16(vget_low_u16(m16))), rep_byte),
            lane_ramp,
        ));
        let idx1 = vreinterpretq_u8_u32(vaddq_u32(
            vmulq_u32(vshlq_n_u32::<2>(vmovl_u16(vget_high_u16(m16))), rep_byte),
            lane_ramp,
        ));

        let dr0 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_r, idx0));
        let dr1 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_r, idx1));
        let dg0 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_g, idx0));
        let dg1 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_g, idx1));
        let db0 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_b, idx0));
        let db1 = vreinterpretq_f32_u8(vqtbl2q_u8(lut_b, idx1));

        let mut br0 = vmaxnmq_f32(vld1q_f32(pr.add(off)), cr0);
        let mut br1 = vmaxnmq_f32(vld1q_f32(pr.add(off + 4)), cr1);
        let mut bg0 = vmaxnmq_f32(vld1q_f32(pg.add(off)), cg0);
        let mut bg1 = vmaxnmq_f32(vld1q_f32(pg.add(off + 4)), cg1);
        let mut bb0 = vmaxnmq_f32(vld1q_f32(pb.add(off)), cb0);
        let mut bb1 = vmaxnmq_f32(vld1q_f32(pb.add(off + 4)), cb1);

        if USE_CUTOFF {
            br0 = vbslq_f32(vcltq_f32(br0, cutoff_v), zero_v, br0);
            br1 = vbslq_f32(vcltq_f32(br1, cutoff_v), zero_v, br1);
            bg0 = vbslq_f32(vcltq_f32(bg0, cutoff_v), zero_v, bg0);
            bg1 = vbslq_f32(vcltq_f32(bg1, cutoff_v), zero_v, bg1);
            bb0 = vbslq_f32(vcltq_f32(bb0, cutoff_v), zero_v, bb0);
            bb1 = vbslq_f32(vcltq_f32(bb1, cutoff_v), zero_v, bb1);
        }

        vst1q_f32(pr.add(off), br0);
        vst1q_f32(pr.add(off + 4), br1);
        vst1q_f32(pg.add(off), bg0);
        vst1q_f32(pg.add(off + 4), bg1);
        vst1q_f32(pb.add(off), bb0);
        vst1q_f32(pb.add(off + 4), bb1);

        cr0 = vmulq_f32(br0, dr0);
        cr1 = vmulq_f32(br1, dr1);
        cg0 = vmulq_f32(bg0, dg0);
        cg1 = vmulq_f32(bg1, dg1);
        cb0 = vmulq_f32(bb0, db0);
        cb1 = vmulq_f32(bb1, db1);
    }
}

/// Fast-path RGB forward + backward propagation for achromatic strips (only Air=0 and Solid=1, ARM64 NEON).
/// Branchless single-decay `vtstq_u32` + `vbslq_f32` select across 8 lanes (bit-exact with scalar).
#[cfg(all(target_arch = "aarch64", target_endian = "little"))]
unsafe fn blur_strip_achromatic_neon<const USE_CUTOFF: bool>(
    sr: &mut [f32],
    sg: &mut [f32],
    sb: &mut [f32],
    sm: &[u8],
    steps: usize,
    air_decay: f32,
    solid_decay: f32,
    cutoff: f32,
) {
    use core::arch::aarch64::*;
    let n = steps.checked_mul(8).expect("strip len overflow");
    assert!(sr.len() >= n && sg.len() >= n && sb.len() >= n && sm.len() >= n);

    let air_v = vdupq_n_f32(air_decay);
    let solid_v = vdupq_n_f32(solid_decay);
    let one_u32 = vdupq_n_u32(1);
    let cutoff_v = vdupq_n_f32(cutoff);
    let zero_v = vdupq_n_f32(0.0);

    let pr = sr.as_mut_ptr();
    let pg = sg.as_mut_ptr();
    let pb = sb.as_mut_ptr();
    let pm = sm.as_ptr();

    let (mut cr0, mut cr1) = (zero_v, zero_v);
    let (mut cg0, mut cg1) = (zero_v, zero_v);
    let (mut cb0, mut cb1) = (zero_v, zero_v);
    let mut off = 0usize;
    while off < n {
        let m16 = vmovl_u8(vld1_u8(pm.add(off)));
        let d0 = vbslq_f32(vtstq_u32(vmovl_u16(vget_low_u16(m16)), one_u32), solid_v, air_v);
        let d1 = vbslq_f32(vtstq_u32(vmovl_u16(vget_high_u16(m16)), one_u32), solid_v, air_v);

        let mut br0 = vmaxnmq_f32(vld1q_f32(pr.add(off)), cr0);
        let mut br1 = vmaxnmq_f32(vld1q_f32(pr.add(off + 4)), cr1);
        let mut bg0 = vmaxnmq_f32(vld1q_f32(pg.add(off)), cg0);
        let mut bg1 = vmaxnmq_f32(vld1q_f32(pg.add(off + 4)), cg1);
        let mut bb0 = vmaxnmq_f32(vld1q_f32(pb.add(off)), cb0);
        let mut bb1 = vmaxnmq_f32(vld1q_f32(pb.add(off + 4)), cb1);

        if USE_CUTOFF {
            br0 = vbslq_f32(vcltq_f32(br0, cutoff_v), zero_v, br0);
            br1 = vbslq_f32(vcltq_f32(br1, cutoff_v), zero_v, br1);
            bg0 = vbslq_f32(vcltq_f32(bg0, cutoff_v), zero_v, bg0);
            bg1 = vbslq_f32(vcltq_f32(bg1, cutoff_v), zero_v, bg1);
            bb0 = vbslq_f32(vcltq_f32(bb0, cutoff_v), zero_v, bb0);
            bb1 = vbslq_f32(vcltq_f32(bb1, cutoff_v), zero_v, bb1);
        }

        vst1q_f32(pr.add(off), br0);
        vst1q_f32(pr.add(off + 4), br1);
        vst1q_f32(pg.add(off), bg0);
        vst1q_f32(pg.add(off + 4), bg1);
        vst1q_f32(pb.add(off), bb0);
        vst1q_f32(pb.add(off + 4), bb1);

        cr0 = vmulq_f32(br0, d0);
        cr1 = vmulq_f32(br1, d1);
        cg0 = vmulq_f32(bg0, d0);
        cg1 = vmulq_f32(bg1, d1);
        cb0 = vmulq_f32(bb0, d0);
        cb1 = vmulq_f32(bb1, d1);
        off += 8;
    }

    (cr0, cr1) = (zero_v, zero_v);
    (cg0, cg1) = (zero_v, zero_v);
    (cb0, cb1) = (zero_v, zero_v);
    let mut s = steps;
    while s > 0 {
        s -= 1;
        let off = s * 8;
        let m16 = vmovl_u8(vld1_u8(pm.add(off)));
        let d0 = vbslq_f32(vtstq_u32(vmovl_u16(vget_low_u16(m16)), one_u32), solid_v, air_v);
        let d1 = vbslq_f32(vtstq_u32(vmovl_u16(vget_high_u16(m16)), one_u32), solid_v, air_v);

        let mut br0 = vmaxnmq_f32(vld1q_f32(pr.add(off)), cr0);
        let mut br1 = vmaxnmq_f32(vld1q_f32(pr.add(off + 4)), cr1);
        let mut bg0 = vmaxnmq_f32(vld1q_f32(pg.add(off)), cg0);
        let mut bg1 = vmaxnmq_f32(vld1q_f32(pg.add(off + 4)), cg1);
        let mut bb0 = vmaxnmq_f32(vld1q_f32(pb.add(off)), cb0);
        let mut bb1 = vmaxnmq_f32(vld1q_f32(pb.add(off + 4)), cb1);

        if USE_CUTOFF {
            br0 = vbslq_f32(vcltq_f32(br0, cutoff_v), zero_v, br0);
            br1 = vbslq_f32(vcltq_f32(br1, cutoff_v), zero_v, br1);
            bg0 = vbslq_f32(vcltq_f32(bg0, cutoff_v), zero_v, bg0);
            bg1 = vbslq_f32(vcltq_f32(bg1, cutoff_v), zero_v, bg1);
            bb0 = vbslq_f32(vcltq_f32(bb0, cutoff_v), zero_v, bb0);
            bb1 = vbslq_f32(vcltq_f32(bb1, cutoff_v), zero_v, bb1);
        }

        vst1q_f32(pr.add(off), br0);
        vst1q_f32(pr.add(off + 4), br1);
        vst1q_f32(pg.add(off), bg0);
        vst1q_f32(pg.add(off + 4), bg1);
        vst1q_f32(pb.add(off), bb0);
        vst1q_f32(pb.add(off + 4), bb1);

        cr0 = vmulq_f32(br0, d0);
        cr1 = vmulq_f32(br1, d1);
        cg0 = vmulq_f32(bg0, d0);
        cg1 = vmulq_f32(bg1, d1);
        cb0 = vmulq_f32(bb0, d0);
        cb1 = vmulq_f32(bb1, d1);
    }
}

/// Portable SIMD fallback for non-AVX2/non-NEON targets.
#[cfg(not(any(
    all(target_arch = "x86_64", target_feature = "avx2"),
    all(target_arch = "aarch64", target_endian = "little")
)))]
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
#[allow(clippy::too_many_arguments)]
fn dispatch_blur_strip(
    sr: &mut [f32],
    sg: &mut [f32],
    sb: &mut [f32],
    sm: &[u8],
    steps: usize,
    lut: DecayLut,
    use_achromatic: bool,
    use_cutoff: bool,
    cutoff: f32,
    use_avx2: bool,
) {
    #[cfg(target_arch = "x86_64")]
    if use_avx2 {
        unsafe {
            match (use_achromatic, use_cutoff) {
                (true, true) => blur_strip_achromatic_avx2::<true>(
                    sr, sg, sb, sm, steps, lut.r[0], lut.r[1], cutoff,
                ),
                (true, false) => blur_strip_achromatic_avx2::<false>(
                    sr, sg, sb, sm, steps, lut.r[0], lut.r[1], cutoff,
                ),
                (false, true) => blur_strip_rgb_avx2::<true>(sr, sg, sb, sm, steps, lut, cutoff),
                (false, false) => blur_strip_rgb_avx2::<false>(sr, sg, sb, sm, steps, lut, cutoff),
            }
        }
        return;
    }
    #[cfg(all(target_arch = "aarch64", target_endian = "little"))]
    {
        let _ = use_avx2;
        unsafe {
            match (use_achromatic, use_cutoff) {
                (true, true) => blur_strip_achromatic_neon::<true>(
                    sr, sg, sb, sm, steps, lut.r[0], lut.r[1], cutoff,
                ),
                (true, false) => blur_strip_achromatic_neon::<false>(
                    sr, sg, sb, sm, steps, lut.r[0], lut.r[1], cutoff,
                ),
                (false, true) => blur_strip_rgb_neon::<true>(sr, sg, sb, sm, steps, lut, cutoff),
                (false, false) => blur_strip_rgb_neon::<false>(sr, sg, sb, sm, steps, lut, cutoff),
            }
        }
    }
    #[cfg(not(any(
        all(target_arch = "x86_64", target_feature = "avx2"),
        all(target_arch = "aarch64", target_endian = "little")
    )))]
    {
        let _ = (use_avx2, use_achromatic);
        if use_cutoff {
            blur_strip_rgb_in_place::<true>(sr, sg, sb, sm, steps, lut, cutoff);
        } else {
            blur_strip_rgb_in_place::<false>(sr, sg, sb, sm, steps, lut, cutoff);
        }
    }
}

/// Packs an 8-column AoS strip into vertical AoSoA, tracks whether any tile uses mode >= 2,
/// and immediately runs the pass-0 vertical blur. Returns `has_chromatic`.
#[inline(always)]
#[allow(clippy::too_many_arguments)]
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
    achromatic_decay: bool,
    use_cutoff: bool,
    cutoff: f32,
    use_avx2: bool,
) -> bool {
    let x_base = sx * 8;
    let lanes = (w - x_base).min(8);
    let src_end = (x_base + lanes).checked_mul(h).expect("pack src overflow");
    let dst_end = h.checked_mul(8).expect("pack dst overflow");
    assert!(
        colors.len() >= src_end
            && mask.len() >= src_end
            && sr.len() >= dst_end
            && sg.len() >= dst_end
            && sb.len() >= dst_end
            && sm.len() >= dst_end
    );

    let mut mask_or = 0u8;
    unsafe {
        let cp = colors.as_ptr();
        let mp = mask.as_ptr();
        let pr = sr.as_mut_ptr();
        let pg = sg.as_mut_ptr();
        let pb = sb.as_mut_ptr();
        let pm = sm.as_mut_ptr();

        if lanes == 8 {
            let base = x_base * h;
            for y in 0..h {
                let row_off = y * 8;
                let col_y = base + y;
                for lane in 0..8 {
                    let src = col_y + lane * h;
                    let c = *cp.add(src);
                    let m = (*mp.add(src)).min(4);
                    mask_or |= m;
                    *pr.add(row_off + lane) = c.x;
                    *pg.add(row_off + lane) = c.y;
                    *pb.add(row_off + lane) = c.z;
                    *pm.add(row_off + lane) = m;
                }
            }
        } else {
            let base = x_base * h;
            for y in 0..h {
                let row_off = y * 8;
                let col_y = base + y;
                for lane in 0..lanes {
                    let src = col_y + lane * h;
                    let c = *cp.add(src);
                    let m = (*mp.add(src)).min(4);
                    mask_or |= m;
                    *pr.add(row_off + lane) = c.x;
                    *pg.add(row_off + lane) = c.y;
                    *pb.add(row_off + lane) = c.z;
                    *pm.add(row_off + lane) = m;
                }
                for lane in lanes..8 {
                    *pr.add(row_off + lane) = 0.0;
                    *pg.add(row_off + lane) = 0.0;
                    *pb.add(row_off + lane) = 0.0;
                    *pm.add(row_off + lane) = 0;
                }
            }
        }
    }

    // Packed masks are clamped to 0..=4; any bit above bit 0 means Water(2), Honey(3), or CrackedBricks(4).
    let has_chromatic = (mask_or & !1u8) != 0;
    dispatch_blur_strip(
        sr,
        sg,
        sb,
        sm,
        h,
        lut,
        achromatic_decay && !has_chromatic,
        use_cutoff,
        cutoff,
        use_avx2,
    );
    has_chromatic
}

/// Direct AVX2 AoS3 unpack from horizontal AoSoA planes into column-major `Vec3[]`,
/// eliminating the redundant `br`/`bg`/`bb` stack copy buffers.
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
#[allow(clippy::too_many_arguments)]
unsafe fn unpack_h_to_col_strip_avx2(
    sx: usize,
    out_cols: &mut [Vec3],
    h_r: &[f32],
    h_g: &[f32],
    h_b: &[f32],
    w: usize,
    h: usize,
    h_strip: usize,
) {
    use core::arch::x86_64::*;
    const _: () = assert!(core::mem::size_of::<Vec3>() == 12);

    let x_base = sx * 8;
    if w == 0 || h == 0 || x_base >= w {
        return;
    }
    let x_lanes = (w - x_base).min(8);
    let strips_y = h.div_ceil(8);
    let h_req = (strips_y - 1)
        .checked_mul(h_strip)
        .and_then(|o| o.checked_add((x_base + x_lanes).checked_mul(8)?))
        .expect("unpack h index overflow");
    let out_req = x_lanes.checked_mul(h).expect("unpack out index overflow");
    assert!(
        h_r.len() >= h_req && h_g.len() >= h_req && h_b.len() >= h_req && out_cols.len() >= out_req
    );

    let pr = h_r.as_ptr();
    let pg = h_g.as_ptr();
    let pb = h_b.as_ptr();
    let pout = out_cols.as_mut_ptr();

    if x_lanes == 8 {
        let ir0 = _mm256_setr_epi32(0, 0, 0, 1, 0, 0, 2, 0);
        let ig0 = _mm256_setr_epi32(0, 0, 0, 0, 1, 0, 0, 2);
        let ib0 = _mm256_setr_epi32(0, 0, 0, 0, 0, 1, 0, 0);

        let ir1 = _mm256_setr_epi32(0, 3, 0, 0, 4, 0, 0, 5);
        let ig1 = _mm256_setr_epi32(0, 0, 3, 0, 0, 4, 0, 0);
        let ib1 = _mm256_setr_epi32(2, 0, 0, 3, 0, 0, 4, 0);

        let ir2 = _mm256_setr_epi32(0, 0, 6, 0, 0, 7, 0, 0);
        let ig2 = _mm256_setr_epi32(5, 0, 0, 6, 0, 0, 7, 0);
        let ib2 = _mm256_setr_epi32(0, 5, 0, 0, 6, 0, 0, 7);

        let full_sy = h / 8;
        for sy in 0..full_sy {
            let h_block_base = sy * h_strip + x_base * 8;
            let y_base = sy * 8;
            for r in 0..8 {
                let off = h_block_base + r * 8;
                let vr = _mm256_loadu_ps(pr.add(off));
                let vg = _mm256_loadu_ps(pg.add(off));
                let vb = _mm256_loadu_ps(pb.add(off));

                let o0 = _mm256_blend_ps::<0x24>(
                    _mm256_blend_ps::<0x92>(
                        _mm256_permutevar8x32_ps(vr, ir0),
                        _mm256_permutevar8x32_ps(vg, ig0),
                    ),
                    _mm256_permutevar8x32_ps(vb, ib0),
                );
                let o1 = _mm256_blend_ps::<0x49>(
                    _mm256_blend_ps::<0x24>(
                        _mm256_permutevar8x32_ps(vr, ir1),
                        _mm256_permutevar8x32_ps(vg, ig1),
                    ),
                    _mm256_permutevar8x32_ps(vb, ib1),
                );
                let o2 = _mm256_blend_ps::<0x92>(
                    _mm256_blend_ps::<0x49>(
                        _mm256_permutevar8x32_ps(vr, ir2),
                        _mm256_permutevar8x32_ps(vg, ig2),
                    ),
                    _mm256_permutevar8x32_ps(vb, ib2),
                );

                let dst = pout.add(r * h + y_base) as *mut f32;
                _mm256_storeu_ps(dst, o0);
                _mm256_storeu_ps(dst.add(8), o1);
                _mm256_storeu_ps(dst.add(16), o2);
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
                    *pout.add(col_off + c) = Vec3 {
                        x: *pr.add(off + c),
                        y: *pg.add(off + c),
                        z: *pb.add(off + c),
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
                    *pout.add(col_off + c) = Vec3 {
                        x: *pr.add(off + c),
                        y: *pg.add(off + c),
                        z: *pb.add(off + c),
                    };
                }
            }
        }
    }
}

/// Direct ARM64 NEON AoS3 unpack using hardware `vst3q_f32` (interleaves 3 channels
/// into 4 contiguous Vec3s per instruction, zero shuffle ops and zero stack copies).
#[cfg(all(target_arch = "aarch64", target_endian = "little"))]
unsafe fn unpack_h_to_col_strip_neon(
    sx: usize,
    out_cols: &mut [Vec3],
    h_r: &[f32],
    h_g: &[f32],
    h_b: &[f32],
    w: usize,
    h: usize,
    h_strip: usize,
) {
    use core::arch::aarch64::*;
    const _: () = assert!(core::mem::size_of::<Vec3>() == 12);

    let x_base = sx * 8;
    if w == 0 || h == 0 || x_base >= w {
        return;
    }
    let x_lanes = (w - x_base).min(8);
    let strips_y = h.div_ceil(8);
    let h_req = (strips_y - 1)
        .checked_mul(h_strip)
        .and_then(|o| o.checked_add((x_base + x_lanes).checked_mul(8)?))
        .expect("unpack h index overflow");
    let out_req = x_lanes.checked_mul(h).expect("unpack out index overflow");
    assert!(
        h_r.len() >= h_req && h_g.len() >= h_req && h_b.len() >= h_req && out_cols.len() >= out_req
    );

    let pr = h_r.as_ptr();
    let pg = h_g.as_ptr();
    let pb = h_b.as_ptr();
    let pout = out_cols.as_mut_ptr();

    if x_lanes == 8 {
        let full_sy = h / 8;
        for sy in 0..full_sy {
            let h_block_base = sy * h_strip + x_base * 8;
            let y_base = sy * 8;
            for r in 0..8 {
                let off = h_block_base + r * 8;
                let dst = pout.add(r * h + y_base) as *mut f32;
                let lo = float32x4x3_t(
                    vld1q_f32(pr.add(off)),
                    vld1q_f32(pg.add(off)),
                    vld1q_f32(pb.add(off)),
                );
                let hi = float32x4x3_t(
                    vld1q_f32(pr.add(off + 4)),
                    vld1q_f32(pg.add(off + 4)),
                    vld1q_f32(pb.add(off + 4)),
                );
                vst3q_f32(dst, lo);
                vst3q_f32(dst.add(12), hi);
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
                    *pout.add(col_off + c) = Vec3 {
                        x: *pr.add(off + c),
                        y: *pg.add(off + c),
                        z: *pb.add(off + c),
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
                    *pout.add(col_off + c) = Vec3 {
                        x: *pr.add(off + c),
                        y: *pg.add(off + c),
                        z: *pb.add(off + c),
                    };
                }
            }
        }
    }
}

#[cfg(not(any(
    all(target_arch = "x86_64", target_feature = "avx2"),
    all(target_arch = "aarch64", target_endian = "little")
)))]
#[inline(always)]
#[allow(clippy::too_many_arguments)]
fn unpack_h_to_col_strip_scalar(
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

#[inline(always)]
#[allow(clippy::too_many_arguments)]
fn unpack_h_to_col_strip(
    sx: usize,
    out_cols: &mut [Vec3],
    h_r: &[f32],
    h_g: &[f32],
    h_b: &[f32],
    w: usize,
    h: usize,
    h_strip: usize,
    use_avx2: bool,
) {
    #[cfg(target_arch = "x86_64")]
    if use_avx2 {
        unsafe { unpack_h_to_col_strip_avx2(sx, out_cols, h_r, h_g, h_b, w, h, h_strip) };
        return;
    }
    #[cfg(all(target_arch = "aarch64", target_endian = "little"))]
    {
        let _ = use_avx2;
        unsafe { unpack_h_to_col_strip_neon(sx, out_cols, h_r, h_g, h_b, w, h, h_strip) };
    }
    #[cfg(not(any(
        all(target_arch = "x86_64", target_feature = "avx2"),
        all(target_arch = "aarch64", target_endian = "little")
    )))]
    {
        let _ = use_avx2;
        unpack_h_to_col_strip_scalar(sx, out_cols, h_r, h_g, h_b, w, h, h_strip);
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
    st.ensure_light_capacity(v_len, h_len, strips_x, strips_y);

    let use_cutoff = zero_cutoff > 0.0;
    let lut = DecayLut::from_decays(decays);
    // Guard achromatic fast-path with bitwise equality so asymmetric or signed-zero decays stay bit-exact.
    let achromatic_decay = decays[0].x.to_bits() == decays[0].y.to_bits()
        && decays[0].x.to_bits() == decays[0].z.to_bits()
        && decays[1].x.to_bits() == decays[1].y.to_bits()
        && decays[1].x.to_bits() == decays[1].z.to_bits();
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
        v_chrom,
        h_chrom,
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

    let v_chrom = &mut v_chrom[..strips_x];
    let h_chrom = &mut h_chrom[..strips_y];

    if single_threaded {
        // Zero Rayon fork-join overhead on 1-worker config
        for sx in 0..strips_x {
            let off = sx * v_strip;
            v_chrom[sx] = pack_and_blur_v_strip(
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
                achromatic_decay,
                use_cutoff,
                zero_cutoff,
                use_avx2,
            ) as u8;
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
            let has_chrom = transpose_v_to_h_strip_u8(v_m, sm, w, h, v_strip, sy);
            h_chrom[sy] = has_chrom as u8;
            dispatch_blur_strip(
                sr,
                sg,
                sb,
                sm,
                w,
                lut,
                achromatic_decay && !has_chrom,
                use_cutoff,
                zero_cutoff,
                use_avx2,
            );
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
                dispatch_blur_strip(
                    sr,
                    sg,
                    sb,
                    sm,
                    h,
                    lut,
                    achromatic_decay && v_chrom[sx] == 0,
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
                let sm = &h_m[off..off + h_strip];
                transpose_v_to_h_strip_f32(v_r, sr, w, h, v_strip, sy, use_avx2);
                transpose_v_to_h_strip_f32(v_g, sg, w, h, v_strip, sy, use_avx2);
                transpose_v_to_h_strip_f32(v_b, sb, w, h, v_strip, sy, use_avx2);
                dispatch_blur_strip(
                    sr,
                    sg,
                    sb,
                    sm,
                    w,
                    lut,
                    achromatic_decay && h_chrom[sy] == 0,
                    use_cutoff,
                    zero_cutoff,
                    use_avx2,
                );
            }
        }

        let col_strip_elems = h * 8;
        for (sx, col_chunk) in colors.chunks_mut(col_strip_elems).enumerate() {
            unpack_h_to_col_strip(sx, col_chunk, h_r, h_g, h_b, w, h, h_strip, use_avx2);
        }
        return;
    }

    pool.as_ref().unwrap().install(|| {
        // Stage 1 (FUSED): Pack AoS -> vertical AoSoA + Pass-0 Vertical Blur (RGB ILP + achromatic/vpermps)
        v_r.par_chunks_mut(v_strip)
            .zip(v_g.par_chunks_mut(v_strip))
            .zip(v_b.par_chunks_mut(v_strip))
            .zip(v_m.par_chunks_mut(v_strip))
            .zip(v_chrom.par_iter_mut())
            .enumerate()
            .for_each(|(sx, ((((sr, sg), sb), sm), vc))| {
                *vc = pack_and_blur_v_strip(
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
                    achromatic_decay,
                    use_cutoff,
                    zero_cutoff,
                    use_avx2,
                ) as u8;
            });

        // Stage 2 (FUSED): AVX2 8x8 V->H transpose (colors + 1-byte mask) + Pass-0 Horizontal Blur
        h_r.par_chunks_mut(h_strip)
            .zip(h_g.par_chunks_mut(h_strip))
            .zip(h_b.par_chunks_mut(h_strip))
            .zip(h_m.par_chunks_mut(h_strip))
            .zip(h_chrom.par_iter_mut())
            .enumerate()
            .for_each(|(sy, ((((sr, sg), sb), sm), hc))| {
                transpose_v_to_h_strip_f32(v_r, sr, w, h, v_strip, sy, use_avx2);
                transpose_v_to_h_strip_f32(v_g, sg, w, h, v_strip, sy, use_avx2);
                transpose_v_to_h_strip_f32(v_b, sb, w, h, v_strip, sy, use_avx2);
                let has_chrom = transpose_v_to_h_strip_u8(v_m, sm, w, h, v_strip, sy);
                *hc = has_chrom as u8;
                dispatch_blur_strip(
                    sr,
                    sg,
                    sb,
                    sm,
                    w,
                    lut,
                    achromatic_decay && !has_chrom,
                    use_cutoff,
                    zero_cutoff,
                    use_avx2,
                );
            });

        // Subsequent passes: mask and chromatic flags stay resident in v_m/v_chrom and h_m/h_chrom
        for _ in 1..passes {
            v_r.par_chunks_mut(v_strip)
                .zip(v_g.par_chunks_mut(v_strip))
                .zip(v_b.par_chunks_mut(v_strip))
                .zip(v_m.par_chunks(v_strip))
                .zip(v_chrom.par_iter())
                .enumerate()
                .for_each(|(sx, ((((sr, sg), sb), sm), &vc))| {
                    transpose_h_to_v_strip_f32(h_r, sr, w, h, h_strip, sx, use_avx2);
                    transpose_h_to_v_strip_f32(h_g, sg, w, h, h_strip, sx, use_avx2);
                    transpose_h_to_v_strip_f32(h_b, sb, w, h, h_strip, sx, use_avx2);
                    dispatch_blur_strip(
                        sr,
                        sg,
                        sb,
                        sm,
                        h,
                        lut,
                        achromatic_decay && vc == 0,
                        use_cutoff,
                        zero_cutoff,
                        use_avx2,
                    );
                });

            h_r.par_chunks_mut(h_strip)
                .zip(h_g.par_chunks_mut(h_strip))
                .zip(h_b.par_chunks_mut(h_strip))
                .zip(h_m.par_chunks(h_strip))
                .zip(h_chrom.par_iter())
                .enumerate()
                .for_each(|(sy, ((((sr, sg), sb), sm), &hc))| {
                    transpose_v_to_h_strip_f32(v_r, sr, w, h, v_strip, sy, use_avx2);
                    transpose_v_to_h_strip_f32(v_g, sg, w, h, v_strip, sy, use_avx2);
                    transpose_v_to_h_strip_f32(v_b, sb, w, h, v_strip, sy, use_avx2);
                    dispatch_blur_strip(
                        sr,
                        sg,
                        sb,
                        sm,
                        w,
                        lut,
                        achromatic_decay && hc == 0,
                        use_cutoff,
                        zero_cutoff,
                        use_avx2,
                    );
                });
        }

        // Final parallel unpack: 8-column strip tiles from horizontal AoSoA -> column-major Vec3[]
        let col_strip_elems = h * 8;
        colors
            .par_chunks_mut(col_strip_elems)
            .enumerate()
            .for_each(|(sx, col_chunk)| {
                unpack_h_to_col_strip(sx, col_chunk, h_r, h_g, h_b, w, h, h_strip, use_avx2);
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
