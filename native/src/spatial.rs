use crate::NpcBounds;

/// Words per spatial cell: 4 × u64 = 256 bits (covers Terraria's Main.maxNPCs = 200).
pub const WORDS_PER_CELL: usize = 4;
pub const MAX_TRACKED_NPCS: u32 = 256;

/// Rebuilds a flat spatial hash bitset grid from a contiguous array of active NPC AABBs.
///
/// Output layout: cell `(cx, cy)` occupies `out_bitsets[(cy * grid_w + cx) * 4 .. +4]`.
pub fn rebuild_spatial_bitset(
    npcs: &[NpcBounds],
    origin_x: f32,
    origin_y: f32,
    cell_size: f32,
    grid_w: usize,
    grid_h: usize,
    out_bitsets: &mut [u64],
) {
    let total_words = grid_w * grid_h * WORDS_PER_CELL;
    out_bitsets[..total_words].fill(0);

    let inv_cell = 1.0 / cell_size;
    let max_cx = (grid_w - 1) as isize;
    let max_cy = (grid_h - 1) as isize;

    for npc in npcs {
        if npc.npc_index >= MAX_TRACKED_NPCS {
            continue;
        }
        if !npc.min_x.is_finite()
            || !npc.min_y.is_finite()
            || !npc.max_x.is_finite()
            || !npc.max_y.is_finite()
        {
            continue;
        }
        if npc.max_x < npc.min_x || npc.max_y < npc.min_y {
            continue;
        }

        let x0 = ((npc.min_x - origin_x) * inv_cell).floor() as isize;
        let y0 = ((npc.min_y - origin_y) * inv_cell).floor() as isize;
        let x1 = ((npc.max_x - origin_x) * inv_cell).floor() as isize;
        let y1 = ((npc.max_y - origin_y) * inv_cell).floor() as isize;

        if x1 < 0 || y1 < 0 || x0 > max_cx || y0 > max_cy {
            continue;
        }

        let cx0 = x0.max(0) as usize;
        let cy0 = y0.max(0) as usize;
        let cx1 = x1.min(max_cx) as usize;
        let cy1 = y1.min(max_cy) as usize;

        let word = (npc.npc_index as usize) >> 6;
        let bit = 1u64 << ((npc.npc_index as usize) & 63);

        for cy in cy0..=cy1 {
            let row_base = cy * grid_w;
            for cx in cx0..=cx1 {
                let cell_off = (row_base + cx) * WORDS_PER_CELL;
                out_bitsets[cell_off + word] |= bit;
            }
        }
    }
}
