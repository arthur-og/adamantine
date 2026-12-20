use adamantine::light::{blur_aosoa_simd, blur_scalar_reference};
use adamantine::{
    adm_abi_version, adm_dust_cull_batch, adm_engine_create, adm_engine_destroy, adm_light_blur,
    adm_spatial_rebuild, DustSample, EngineState, NpcBounds, Vec3, ADM_ABI_VERSION,
    ADM_ERR_INVALID_DIM, ADM_ERR_NULL_PTR, ADM_OK,
};

fn default_decays() -> [Vec3; 5] {
    [
        Vec3 { x: 0.91, y: 0.91, z: 0.91 }, // None (Air)
        Vec3 { x: 0.56, y: 0.56, z: 0.56 }, // Solid
        Vec3 { x: 0.88, y: 0.96, z: 1.015 }, // Water (intentionally distinct RGB)
        Vec3 { x: 0.75, y: 0.70, z: 0.60 }, // Honey
        Vec3 { x: 0.72, y: 0.72, z: 0.72 }, // CrackedBricks
    ]
}

fn make_deterministic_scene(w: usize, h: usize) -> (Vec<Vec3>, Vec<u8>) {
    let mut colors = vec![Vec3::default(); w * h];
    let mut mask = vec![0u8; w * h];
    let mut seed: u64 = 0x5EED_CAFE_1234_5678;

    let mut next_u32 = || {
        seed = seed.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
        (seed >> 32) as u32
    };

    for x in 0..w {
        for y in 0..h {
            let idx = x * h + y;
            let r = next_u32();
            mask[idx] = (r % 6) as u8; // includes out-of-range 5 to test clamping
            if (r & 31) == 0 {
                colors[idx] = Vec3 {
                    x: ((next_u32() % 1000) as f32) / 700.0,
                    y: ((next_u32() % 1000) as f32) / 700.0,
                    z: ((next_u32() % 1000) as f32) / 700.0,
                };
            }
        }
    }
    (colors, mask)
}

fn max_abs_diff(a: &[Vec3], b: &[Vec3]) -> f32 {
    assert_eq!(a.len(), b.len());
    let mut max_err = 0.0f32;
    for (ca, cb) in a.iter().zip(b.iter()) {
        max_err = max_err
            .max((ca.x - cb.x).abs())
            .max((ca.y - cb.y).abs())
            .max((ca.z - cb.z).abs());
    }
    max_err
}

#[test]
fn light_blur_simd_matches_scalar_parity_across_dimensions() {
    let decays = default_decays();
    let cases = [
        (1usize, 1usize, 1u32, 0.0f32),
        (7, 13, 1, 0.0),
        (8, 8, 2, 0.0),
        (15, 17, 2, 0.0185),
        (160, 100, 1, 0.0185),
        (160, 100, 2, 0.0185),
        (161, 99, 2, 0.0185),
        (240, 140, 2, 0.0185),
        (256, 180, 2, 0.0185), // > 40,000 tiles: exercises Rayon parallel path
    ];

    for threads in [1usize, 2, 4] {
        let mut state = EngineState::new(threads).expect("engine state");
        for (w, h, passes, cutoff) in cases {
            let (base_colors, mask) = make_deterministic_scene(w, h);
            let mut simd_colors = base_colors.clone();
            let mut scalar_colors = base_colors;

            blur_aosoa_simd(&mut state, &mut simd_colors, &mask, &decays, w, h, passes, cutoff);
            blur_scalar_reference(&mut scalar_colors, &mask, &decays, w, h, passes, cutoff);

            let err = max_abs_diff(&simd_colors, &scalar_colors);
            assert!(
                err <= 1e-6,
                "parity failed for t={threads} {w}x{h} passes={passes} cutoff={cutoff}: max_err={err}"
            );
        }
    }
}

fn assert_bit_exact(actual: &[Vec3], expected: &[Vec3], label: &str) {
    assert_eq!(actual.len(), expected.len(), "{label}: length mismatch");
    for (i, (a, e)) in actual.iter().zip(expected.iter()).enumerate() {
        assert!(
            a.x.to_bits() == e.x.to_bits()
                && a.y.to_bits() == e.y.to_bits()
                && a.z.to_bits() == e.z.to_bits(),
            "{label}: bit mismatch at idx {i}: actual=({:?} {:#x}, {:?} {:#x}, {:?} {:#x}) expected=({:?} {:#x}, {:?} {:#x}, {:?} {:#x})",
            a.x,
            a.x.to_bits(),
            a.y,
            a.y.to_bits(),
            a.z,
            a.z.to_bits(),
            e.x,
            e.x.to_bits(),
            e.y,
            e.y.to_bits(),
            e.z,
            e.z.to_bits(),
        );
    }
    assert_eq!(max_abs_diff(actual, expected), 0.0, "{label}: nonzero max_abs_diff");
}

fn make_scene_with_modes(w: usize, h: usize, mode_mod: u32) -> (Vec<Vec3>, Vec<u8>) {
    let mut colors = vec![Vec3::default(); w * h];
    let mut mask = vec![0u8; w * h];
    let mut seed: u64 = 0xD00D_F00D_5678_1234;

    let mut next_u32 = || {
        seed = seed.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
        (seed >> 32) as u32
    };

    for x in 0..w {
        for y in 0..h {
            let idx = x * h + y;
            let r = next_u32();
            mask[idx] = (r % mode_mod) as u8;
            if (r & 15) == 0 {
                colors[idx] = Vec3 {
                    x: ((next_u32() % 1000) as f32) / 700.0,
                    y: ((next_u32() % 1000) as f32) / 700.0,
                    z: ((next_u32() % 1000) as f32) / 700.0,
                };
            }
        }
    }
    (colors, mask)
}

#[test]
fn light_blur_bit_exact_achromatic_mixed_and_asymmetric_decay() {
    let cases = [
        (1usize, 1usize, 1u32, 0.0f32),
        (7, 13, 2, 0.0),
        (8, 8, 2, 0.0185),
        (15, 17, 2, 0.0185),
        (160, 100, 1, 0.0185),
        (160, 100, 2, 0.0185),
        (161, 99, 2, 0.0),
        (256, 180, 2, 0.0185),
    ];

    let default = default_decays();
    let asymmetric_achromatic_decays = [
        Vec3 { x: 0.91, y: 0.87, z: 0.94 }, // asymmetric Air
        Vec3 { x: 0.56, y: 0.61, z: 0.52 }, // asymmetric Solid
        Vec3 { x: 0.88, y: 0.96, z: 1.015 },
        Vec3 { x: 0.75, y: 0.70, z: 0.60 },
        Vec3 { x: 0.72, y: 0.72, z: 0.72 },
    ];

    for threads in [1usize, 4] {
        let mut state = EngineState::new(threads).expect("engine state");
        for (w, h, passes, cutoff) in cases {
            // (a) Achromatic-only grid (Air=0, Solid=1)
            let (base_a, mask_a) = make_scene_with_modes(w, h, 2);
            let mut simd_a = base_a.clone();
            let mut scalar_a = base_a.clone();
            blur_aosoa_simd(&mut state, &mut simd_a, &mask_a, &default, w, h, passes, cutoff);
            blur_scalar_reference(&mut scalar_a, &mask_a, &default, w, h, passes, cutoff);
            assert_bit_exact(
                &simd_a,
                &scalar_a,
                &format!("achromatic t={threads} {w}x{h} p={passes} c={cutoff}"),
            );

            // (b) Mixed grid (Air=0, Solid=1, Water=2, Honey=3, CrackedBricks=4, clamped=5)
            let (base_m, mask_m) = make_scene_with_modes(w, h, 6);
            let mut simd_m = base_m.clone();
            let mut scalar_m = base_m;
            blur_aosoa_simd(&mut state, &mut simd_m, &mask_m, &default, w, h, passes, cutoff);
            blur_scalar_reference(&mut scalar_m, &mask_m, &default, w, h, passes, cutoff);
            assert_bit_exact(
                &simd_m,
                &scalar_m,
                &format!("mixed t={threads} {w}x{h} p={passes} c={cutoff}"),
            );

            // (c) Achromatic mask grid with asymmetric RGB air/solid decay (guard fallback)
            let mut simd_asym = base_a.clone();
            let mut scalar_asym = base_a;
            blur_aosoa_simd(
                &mut state,
                &mut simd_asym,
                &mask_a,
                &asymmetric_achromatic_decays,
                w,
                h,
                passes,
                cutoff,
            );
            blur_scalar_reference(
                &mut scalar_asym,
                &mask_a,
                &asymmetric_achromatic_decays,
                w,
                h,
                passes,
                cutoff,
            );
            assert_bit_exact(
                &simd_asym,
                &scalar_asym,
                &format!("asym-decay t={threads} {w}x{h} p={passes} c={cutoff}"),
            );
        }
    }
}

#[test]
fn ffi_lifecycle_and_error_guards() {
    assert_eq!(adm_abi_version(), ADM_ABI_VERSION);

    // Simulate 5 consecutive mod reloads
    for _ in 0..5 {
        let st = adm_engine_create(4);
        assert!(!st.is_null());
        unsafe { adm_engine_destroy(st) };
    }
    // Null destroy must be a safe no-op
    unsafe { adm_engine_destroy(std::ptr::null_mut()) };

    let st = adm_engine_create(2);
    assert!(!st.is_null());

    let decays = default_decays();
    let mut colors = vec![Vec3::default(); 16];
    let mask = vec![0u8; 16];

    unsafe {
        // Null checks
        assert_eq!(
            adm_light_blur(
                std::ptr::null_mut(),
                colors.as_mut_ptr(),
                mask.as_ptr(),
                decays.as_ptr(),
                4,
                4,
                1,
                0.0
            ),
            ADM_ERR_NULL_PTR
        );
        // Invalid dimensions
        assert_eq!(
            adm_light_blur(st, colors.as_mut_ptr(), mask.as_ptr(), decays.as_ptr(), 0, 4, 1, 0.0),
            ADM_ERR_INVALID_DIM
        );
        assert_eq!(
            adm_light_blur(st, colors.as_mut_ptr(), mask.as_ptr(), decays.as_ptr(), -5, 4, 1, 0.0),
            ADM_ERR_INVALID_DIM
        );
        assert_eq!(
            adm_light_blur(
                st,
                colors.as_mut_ptr(),
                mask.as_ptr(),
                decays.as_ptr(),
                4,
                4,
                1,
                f32::NAN
            ),
            ADM_ERR_INVALID_DIM
        );
        // Oversized dimension (> MAX_LIGHT_DIM) must fail safely instead of overflowing/aborting
        assert_eq!(
            adm_light_blur(
                st,
                colors.as_mut_ptr(),
                mask.as_ptr(),
                decays.as_ptr(),
                100_000,
                100_000,
                1,
                0.0
            ),
            ADM_ERR_INVALID_DIM
        );
        // Subnormal cell_size (1.0 / cell_size == inf) must fail safely
        let mut dummy_bits = [0u64; 4];
        assert_eq!(
            adm_spatial_rebuild(
                st,
                std::ptr::null(),
                0,
                0.0,
                0.0,
                1.0e-42,
                1,
                1,
                dummy_bits.as_mut_ptr(),
                4
            ),
            ADM_ERR_INVALID_DIM
        );
        // Valid call
        assert_eq!(
            adm_light_blur(st, colors.as_mut_ptr(), mask.as_ptr(), decays.as_ptr(), 4, 4, 2, 0.0185),
            ADM_OK
        );

        adm_engine_destroy(st);
    }
}

#[test]
fn spatial_bitset_sets_expected_cells_and_clamps() {
    let gw = 8u32;
    let gh = 8u32;
    let mut bitsets = vec![0xFFFF_FFFF_FFFF_FFFFu64; (gw * gh * 4) as usize];

    let npcs = [
        // Covers cells (0,0) and (1,0)
        NpcBounds {
            min_x: 10.0,
            min_y: 10.0,
            max_x: 140.0,
            max_y: 50.0,
            npc_index: 5,
        },
        // High NPC index (199 -> word 3, bit 7)
        NpcBounds {
            min_x: 256.0,
            min_y: 256.0,
            max_x: 280.0,
            max_y: 280.0,
            npc_index: 199,
        },
        // Malformed NaN AABB must be safely ignored
        NpcBounds {
            min_x: f32::NAN,
            min_y: 0.0,
            max_x: 10.0,
            max_y: 10.0,
            npc_index: 12,
        },
    ];

    let status = unsafe {
        adm_spatial_rebuild(
            std::ptr::null_mut(),
            npcs.as_ptr(),
            npcs.len() as u32,
            0.0,
            0.0,
            128.0,
            gw,
            gh,
            bitsets.as_mut_ptr(),
            bitsets.len() as u32,
        )
    };
    assert_eq!(status, ADM_OK);

    // Cell (0,0) and (1,0) have NPC 5
    assert_eq!(bitsets[0], 1u64 << 5);
    assert_eq!(bitsets[4], 1u64 << 5);
    // Cell (2,2) has NPC 199 in word 3 (199 = 3*64 + 7)
    let cell_2_2 = ((2 * gw + 2) * 4) as usize;
    assert_eq!(bitsets[cell_2_2 + 3], 1u64 << 7);
    // Unoccupied cell (7,7) was cleared to 0
    let cell_7_7 = ((7 * gw + 7) * 4) as usize;
    assert_eq!(&bitsets[cell_7_7..cell_7_7 + 4], &[0, 0, 0, 0]);
}

#[test]
fn dust_cull_respects_view_and_protected_types() {
    let samples = [
        // Inside view -> keep (0)
        DustSample { x: 100.0, y: 100.0, dust_type: 1, active: 1, _pad: 0, index: 0 },
        // Outside view, unprotected -> cull (1)
        DustSample { x: 900.0, y: 100.0, dust_type: 2, active: 1, _pad: 0, index: 1 },
        // Outside view, protected (type 65) -> keep (0)
        DustSample { x: -500.0, y: 100.0, dust_type: 65, active: 1, _pad: 0, index: 2 },
        // Outside view, inactive -> keep/ignore (0)
        DustSample { x: 900.0, y: 900.0, dust_type: 2, active: 0, _pad: 0, index: 3 },
    ];
    let mut protected = [0u64; 4];
    protected[65 / 64] |= 1u64 << (65 % 64);
    let mut out = [99u8; 4];

    let status = unsafe {
        adm_dust_cull_batch(
            samples.as_ptr(),
            samples.len() as u32,
            0.0,
            0.0,
            500.0,
            500.0,
            protected.as_ptr(),
            protected.len() as u32,
            out.as_mut_ptr(),
        )
    };
    assert_eq!(status, ADM_OK);
    assert_eq!(out, [0, 1, 0, 0]);
}
