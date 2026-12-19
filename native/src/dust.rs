use crate::DustSample;

/// Evaluates a batch of dust particles and marks purely cosmetic off-screen
/// particles as cullable (`1`), preserving any dust type whose bit is set in
/// `protected_types_bitset`.
pub fn cull_dust_batch(
    samples: &[DustSample],
    view_min_x: f32,
    view_min_y: f32,
    view_max_x: f32,
    view_max_y: f32,
    protected_types_bitset: &[u64],
    out_should_cull: &mut [u8],
) {
    for (sample, out) in samples.iter().zip(out_should_cull.iter_mut()) {
        if sample.active == 0 {
            *out = 0;
            continue;
        }

        let in_view = sample.x >= view_min_x
            && sample.x <= view_max_x
            && sample.y >= view_min_y
            && sample.y <= view_max_y;

        if in_view {
            *out = 0;
            continue;
        }

        let dt = sample.dust_type as usize;
        let word = dt >> 6;
        let is_protected = word < protected_types_bitset.len()
            && ((protected_types_bitset[word] >> (dt & 63)) & 1) != 0;

        *out = u8::from(!is_protected);
    }
}
