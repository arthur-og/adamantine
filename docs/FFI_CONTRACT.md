# FFI Contract (`libadamantine.so` / `adamantine.dll`)

> **Rule**: Any breaking change to this contract MUST bump `ADM_ABI_VERSION` in `native/src/lib.rs` AND `NativeBridge.ExpectedAbiVersion` in `mod/Core/NativeBridge.cs` in the same commit.

## ABI Version

- Current `ADM_ABI_VERSION`: `1`
- Calling convention: `extern "C"` (`CallConvCdecl`)
- Platform targets: `x86_64-unknown-linux-gnu` (`libadamantine.so`), `x86_64-pc-windows-gnu` / `msvc` (`adamantine.dll`), macOS Universal2 `aarch64-apple-darwin` + `x86_64-apple-darwin` (`libadamantine.dylib`, `@rpath` + ad-hoc signed).

## Status Codes (`i32`)

| Value | Name | Meaning |
| --- | --- | --- |
| `0` | `ADM_OK` | Success |
| `-1` | `ADM_ERR_NULL_PTR` | Required pointer argument was null |
| `-2` | `ADM_ERR_INVALID_DIM` | Dimension <= 0, > `8192`, misaligned pointer, non-finite/subnormal float, or byte-size overflow |
| `-3` | `ADM_ERR_PANIC` | Reserved status code (release builds use `panic = "abort"` with upfront defensive validation so valid FFI calls never panic) |

## `#[repr(C)]` Data Structures

### `Vec3` (12 bytes, alignment 4 — matches `Microsoft.Xna.Framework.Vector3`)
```c
typedef struct {
    float x;
    float y;
    float z;
} AdmVec3;
```

### `NpcBounds` (20 bytes, alignment 4)
```c
typedef struct {
    float min_x;
    float min_y;
    float max_x;
    float max_y;
    uint32_t npc_index; // 0..200
} AdmNpcBounds;
```

### `DustSample` (16 bytes, alignment 4)
```c
typedef struct {
    float x;
    float y;
    uint16_t dust_type;
    uint8_t active;
    uint8_t _pad;
    uint32_t index;
} AdmDustSample;
```

## Exported Functions

### Lifecycle & Discovery

- `uint32_t adm_abi_version(void)`
  Returns `ADM_ABI_VERSION` (`1`). Safe to call before `adm_engine_create`.
- `EngineState* adm_engine_create(uint32_t worker_threads)`
  Allocates persistent `EngineState` with a dedicated Rayon pool (`worker_threads` clamped to `1..=8`). Returns `NULL` on failure.
- `void adm_engine_destroy(EngineState* state)`
  Drops `EngineState` and shuts down its Rayon pool. No-op if `state == NULL`. MUST be called before `NativeLibrary.Free`.

### Kernel 1: LightMap Blur

- `int32_t adm_light_blur(EngineState* state, AdmVec3* colors, const uint8_t* mask, const AdmVec3* decays, int32_t width, int32_t height, uint32_t passes, float zero_cutoff)`
  - `colors`: column-major `Vector3[width * height]` (`x * height + y`), mutated in place.
  - `mask`: column-major `uint8_t[width * height]` (`LightMaskMode`, clamped to `0..=4`).
  - `decays`: `AdmVec3[5]` indexed by `LightMaskMode` (`0=None, 1=Solid, 2=Water, 3=Honey, 4=CrackedBricks`).
  - `passes`: number of vertical+horizontal blur iterations (typically `1` or `2`).
  - `zero_cutoff`: light values below this threshold snap to `0.0` during propagation (`0.0` disables cutoff; Terraria uses `0.0185f` in `BlurLine` — verify via parity gate).

### Kernel 2: Spatial Hash Bitset

- `int32_t adm_spatial_rebuild(EngineState* state, const AdmNpcBounds* npcs, uint32_t npc_count, float origin_x, float origin_y, float cell_size, uint32_t grid_w, uint32_t grid_h, uint64_t* out_bitsets, uint32_t out_u64_len)`
  - Writes `grid_w * grid_h * 4` `u64` words into `out_bitsets` (each cell = 4 × `u64` = 256 bits covering `npc_index < 200`).
  - Caller validates `out_u64_len >= grid_w * grid_h * 4`.

### Kernel 3: Batch Dust Culling

- `int32_t adm_dust_cull_batch(const AdmDustSample* samples, uint32_t count, float view_min_x, float view_min_y, float view_max_x, float view_max_y, const uint64_t* protected_types_bitset, uint32_t bitset_words, uint8_t* out_should_cull)`
  - Marks `out_should_cull[i] = 1` iff `samples[i].active != 0`, its position is outside `[view_min, view_max]`, and `samples[i].dust_type` is NOT set in `protected_types_bitset`.
