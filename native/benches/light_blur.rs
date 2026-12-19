use criterion::{black_box, criterion_group, criterion_main, BenchmarkId, Criterion};

use adamantine::light::{blur_aosoa_simd, blur_scalar_reference};
use adamantine::spatial::{rebuild_spatial_bitset, WORDS_PER_CELL};
use adamantine::{EngineState, NpcBounds, Vec3};

fn sample_decays() -> [Vec3; 5] {
    [
        Vec3 { x: 0.91, y: 0.91, z: 0.91 },
        Vec3 { x: 0.56, y: 0.56, z: 0.56 },
        Vec3 { x: 0.88, y: 0.96, z: 0.98 },
        Vec3 { x: 0.75, y: 0.70, z: 0.60 },
        Vec3 { x: 0.72, y: 0.72, z: 0.72 },
    ]
}

fn make_grid(w: usize, h: usize, mixed_liquid: bool) -> (Vec<Vec3>, Vec<u8>) {
    let mut colors = vec![Vec3::default(); w * h];
    let mut mask = vec![0u8; w * h];
    for x in 0..w {
        for y in 0..h {
            let idx = x * h + y;
            mask[idx] = if mixed_liquid {
                ((x * 7 + y * 13) % 5) as u8
            } else {
                ((x * 7 + y * 13) % 2) as u8
            };
            if (x + y) % 19 == 0 {
                colors[idx] = Vec3 { x: 1.0, y: 0.8, z: 0.6 };
            }
        }
    }
    (colors, mask)
}

fn bench_light_blur(c: &mut Criterion) {
    let decays = sample_decays();

    let mut group = c.benchmark_group("light_blur_2passes");
    for (w, h) in [(160usize, 100usize), (240, 140)] {
        for (scene_name, mixed) in [("uniform", false), ("mixed", true)] {
            let (base_colors, mask) = make_grid(w, h, mixed);
            for threads in [1usize, 2, 4] {
                let mut state = EngineState::new(threads).expect("engine state");
                let label = format!("{w}x{h}_{scene_name}_t{threads}");
                group.bench_with_input(BenchmarkId::new("aosoa_simd", &label), &(w, h), |b, _| {
                    let mut colors = base_colors.clone();
                    b.iter(|| {
                        colors.copy_from_slice(&base_colors);
                        blur_aosoa_simd(
                            &mut state,
                            black_box(&mut colors),
                            black_box(&mask),
                            black_box(&decays),
                            w,
                            h,
                            2,
                            0.0185,
                        );
                    });
                });
            }

            let label = format!("{w}x{h}_{scene_name}");
            group.bench_with_input(BenchmarkId::new("scalar_reference", &label), &(w, h), |b, _| {
                let mut colors = base_colors.clone();
                b.iter(|| {
                    colors.copy_from_slice(&base_colors);
                    blur_scalar_reference(
                        black_box(&mut colors),
                        black_box(&mask),
                        black_box(&decays),
                        w,
                        h,
                        2,
                        0.0185,
                    );
                });
            });
        }
    }
    group.finish();
}

fn bench_spatial_rebuild(c: &mut Criterion) {
    let gw = 32usize;
    let gh = 20usize;
    let mut bitsets = vec![0u64; gw * gh * WORDS_PER_CELL];
    let npcs: Vec<NpcBounds> = (0..200u32)
        .map(|i| {
            let x = ((i * 73) % 3800) as f32;
            let y = ((i * 97) % 2400) as f32;
            NpcBounds {
                min_x: x,
                min_y: y,
                max_x: x + 64.0,
                max_y: y + 96.0,
                npc_index: i,
            }
        })
        .collect();

    c.bench_function("spatial_rebuild_200npcs_32x20", |b| {
        b.iter(|| {
            rebuild_spatial_bitset(
                black_box(&npcs),
                0.0,
                0.0,
                128.0,
                gw,
                gh,
                black_box(&mut bitsets),
            );
        });
    });
}

criterion_group!(benches, bench_light_blur, bench_spatial_rebuild);
criterion_main!(benches);
