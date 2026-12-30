#![allow(clippy::too_many_arguments)]

pub mod dust;
pub mod light;
pub mod spatial;
pub mod state;

use std::mem::size_of;
use std::slice;

pub use state::EngineState;

/// Maximum single LightMap axis accepted at the FFI boundary (Terraria screens are ~160x100;
/// 8192x8192 is far beyond any display while preventing integer overflow / OOM aborts).
const MAX_LIGHT_DIM: usize = 8192;

/// ABI version checked by C# NativeBridge on load.
/// Bump together with `NativeBridge.ExpectedAbiVersion` and `docs/FFI_CONTRACT.md`.
pub const ADM_ABI_VERSION: u32 = 1;

pub const ADM_OK: i32 = 0;
pub const ADM_ERR_NULL_PTR: i32 = -1;
pub const ADM_ERR_INVALID_DIM: i32 = -2;
pub const ADM_ERR_PANIC: i32 = -3;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Vec3 {
    pub x: f32,
    pub y: f32,
    pub z: f32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct NpcBounds {
    pub min_x: f32,
    pub min_y: f32,
    pub max_x: f32,
    pub max_y: f32,
    pub npc_index: u32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct DustSample {
    pub x: f32,
    pub y: f32,
    pub dust_type: u16,
    pub active: u8,
    pub _pad: u8,
    pub index: u32,
}

#[no_mangle]
pub extern "C" fn adm_abi_version() -> u32 {
    ADM_ABI_VERSION
}

#[no_mangle]
pub extern "C" fn adm_engine_create(worker_threads: u32) -> *mut EngineState {
    match EngineState::new(worker_threads as usize) {
        Ok(state) => Box::into_raw(Box::new(state)),
        Err(_) => std::ptr::null_mut(),
    }
}

/// # Safety
/// `state` must be either null or a pointer previously returned by `adm_engine_create`
/// that has not yet been destroyed.
#[no_mangle]
pub unsafe extern "C" fn adm_engine_destroy(state: *mut EngineState) {
    if !state.is_null() {
        drop(Box::from_raw(state));
    }
}

/// Replaces `Terraria.Graphics.Light.LightMap.Blur()` with zero per-frame allocations.
///
/// # Safety
/// - `state` must be a valid pointer from `adm_engine_create` with exclusive access.
/// - `colors_ptr` and `mask_ptr` must be valid for `width * height` elements.
/// - `decays_ptr` must be valid for 5 `Vec3` elements.
#[no_mangle]
pub unsafe extern "C" fn adm_light_blur(
    state: *mut EngineState,
    colors_ptr: *mut Vec3,
    mask_ptr: *const u8,
    decays_ptr: *const Vec3,
    width: i32,
    height: i32,
    passes: u32,
    zero_cutoff: f32,
) -> i32 {
    if state.is_null() || colors_ptr.is_null() || mask_ptr.is_null() || decays_ptr.is_null() {
        return ADM_ERR_NULL_PTR;
    }
    if !state.is_aligned() || !colors_ptr.is_aligned() || !decays_ptr.is_aligned() {
        return ADM_ERR_INVALID_DIM;
    }
    if width <= 0 || height <= 0 || !zero_cutoff.is_finite() || zero_cutoff < 0.0 {
        return ADM_ERR_INVALID_DIM;
    }
    let w = width as usize;
    let h = height as usize;
    if w > MAX_LIGHT_DIM || h > MAX_LIGHT_DIM {
        return ADM_ERR_INVALID_DIM;
    }
    let Some(len) = w.checked_mul(h) else {
        return ADM_ERR_INVALID_DIM;
    };
    if len
        .checked_mul(size_of::<Vec3>())
        .is_none_or(|bytes| bytes > isize::MAX as usize)
    {
        return ADM_ERR_INVALID_DIM;
    }

    let st = &mut *state;
    let colors = slice::from_raw_parts_mut(colors_ptr, len);
    let mask = slice::from_raw_parts(mask_ptr, len);
    let decays_slice = slice::from_raw_parts(decays_ptr, 5);
    let decays: [Vec3; 5] = [
        decays_slice[0],
        decays_slice[1],
        decays_slice[2],
        decays_slice[3],
        decays_slice[4],
    ];

    light::blur_aosoa_simd(st, colors, mask, &decays, w, h, passes, zero_cutoff);
    ADM_OK
}

/// Rebuilds the per-cell NPC spatial hash bitset in a single batched FFI call.
///
/// # Safety
/// - `npcs_ptr` must be valid for `npc_count` elements (may be null if `npc_count == 0`).
/// - `out_bitsets_ptr` must be valid for `out_u64_len` elements.
#[no_mangle]
pub unsafe extern "C" fn adm_spatial_rebuild(
    _state: *mut EngineState,
    npcs_ptr: *const NpcBounds,
    npc_count: u32,
    origin_x: f32,
    origin_y: f32,
    cell_size: f32,
    grid_w: u32,
    grid_h: u32,
    out_bitsets_ptr: *mut u64,
    out_u64_len: u32,
) -> i32 {
    if out_bitsets_ptr.is_null() || (npc_count > 0 && npcs_ptr.is_null()) {
        return ADM_ERR_NULL_PTR;
    }
    if !out_bitsets_ptr.is_aligned() || (npc_count > 0 && !npcs_ptr.is_aligned()) {
        return ADM_ERR_INVALID_DIM;
    }
    if grid_w == 0
        || grid_h == 0
        || !cell_size.is_finite()
        || cell_size <= 0.0
        || !(1.0f32 / cell_size).is_finite()
        || !origin_x.is_finite()
        || !origin_y.is_finite()
    {
        return ADM_ERR_INVALID_DIM;
    }

    let gw = grid_w as usize;
    let gh = grid_h as usize;
    let Some(needed_words) = gw
        .checked_mul(gh)
        .and_then(|cells| cells.checked_mul(spatial::WORDS_PER_CELL))
    else {
        return ADM_ERR_INVALID_DIM;
    };

    if (out_u64_len as usize) < needed_words
        || needed_words
            .checked_mul(size_of::<u64>())
            .is_none_or(|bytes| bytes > isize::MAX as usize)
        || (npc_count as usize)
            .checked_mul(size_of::<NpcBounds>())
            .is_none_or(|bytes| bytes > isize::MAX as usize)
    {
        return ADM_ERR_INVALID_DIM;
    }

    let npcs = if npc_count == 0 {
        &[]
    } else {
        slice::from_raw_parts(npcs_ptr, npc_count as usize)
    };
    let out_bitsets = slice::from_raw_parts_mut(out_bitsets_ptr, needed_words);

    spatial::rebuild_spatial_bitset(npcs, origin_x, origin_y, cell_size, gw, gh, out_bitsets);
    ADM_OK
}

/// Marks off-screen cosmetic dust particles for culling in one batched call.
///
/// # Safety
/// - `samples_ptr` and `out_should_cull_ptr` must be valid for `count` elements (if `count > 0`).
/// - `protected_types_bitset_ptr` must be valid for `bitset_words` elements (if `bitset_words > 0`).
#[no_mangle]
pub unsafe extern "C" fn adm_dust_cull_batch(
    samples_ptr: *const DustSample,
    count: u32,
    view_min_x: f32,
    view_min_y: f32,
    view_max_x: f32,
    view_max_y: f32,
    protected_types_bitset_ptr: *const u64,
    bitset_words: u32,
    out_should_cull_ptr: *mut u8,
) -> i32 {
    if count == 0 {
        return ADM_OK;
    }
    if samples_ptr.is_null()
        || out_should_cull_ptr.is_null()
        || (bitset_words > 0 && protected_types_bitset_ptr.is_null())
    {
        return ADM_ERR_NULL_PTR;
    }
    if !samples_ptr.is_aligned()
        || (bitset_words > 0 && !protected_types_bitset_ptr.is_aligned())
    {
        return ADM_ERR_INVALID_DIM;
    }
    if !view_min_x.is_finite()
        || !view_min_y.is_finite()
        || !view_max_x.is_finite()
        || !view_max_y.is_finite()
    {
        return ADM_ERR_INVALID_DIM;
    }

    let n = count as usize;
    if n.checked_mul(size_of::<DustSample>())
        .is_none_or(|bytes| bytes > isize::MAX as usize)
        || (bitset_words as usize)
            .checked_mul(size_of::<u64>())
            .is_none_or(|bytes| bytes > isize::MAX as usize)
    {
        return ADM_ERR_INVALID_DIM;
    }
    let samples = slice::from_raw_parts(samples_ptr, n);
    let out = slice::from_raw_parts_mut(out_should_cull_ptr, n);
    let protected = if bitset_words == 0 {
        &[]
    } else {
        slice::from_raw_parts(protected_types_bitset_ptr, bitset_words as usize)
    };

    dust::cull_dust_batch(
        samples,
        view_min_x,
        view_min_y,
        view_max_x,
        view_max_y,
        protected,
        out,
    );
    ADM_OK
}
