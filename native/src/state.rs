use rayon::{ThreadPool, ThreadPoolBuilder};

/// Persistent native engine state allocated once per Mod.Load() and reused
/// across frames to guarantee zero per-frame heap allocations.
pub struct EngineState {
    /// Dedicated Rayon pool only created when `worker_threads > 1`.
    /// At `worker_threads == 1`, zero background worker threads are spawned.
    pub(crate) pool: Option<ThreadPool>,
    pub(crate) worker_threads: usize,

    // Persistent AoSoA buffers for vertical passes (strips of 8 columns)
    pub(crate) v_r: Vec<f32>,
    pub(crate) v_g: Vec<f32>,
    pub(crate) v_b: Vec<f32>,
    // Packed LightMaskMode indices (0..=4) — 12x smaller than 3x f32 decay buffers
    pub(crate) v_m: Vec<u8>,

    // Persistent AoSoA buffers for horizontal passes (strips of 8 rows)
    pub(crate) h_r: Vec<f32>,
    pub(crate) h_g: Vec<f32>,
    pub(crate) h_b: Vec<f32>,
    pub(crate) h_m: Vec<u8>,

    // Per-strip chromatic mask flags (0 = only Air/Solid, 1 = contains Water/Honey/CrackedBricks)
    pub(crate) v_chrom: Vec<u8>,
    pub(crate) h_chrom: Vec<u8>,
}

impl EngineState {
    pub fn new(worker_threads: usize) -> Result<Self, String> {
        let threads = worker_threads.clamp(1, 8);
        let pool = if threads > 1 {
            Some(
                ThreadPoolBuilder::new()
                    .num_threads(threads)
                    .thread_name(|i| format!("adm-worker-{i}"))
                    .build()
                    .map_err(|e| format!("failed to build rayon pool: {e}"))?,
            )
        } else {
            None
        };

        Ok(Self {
            pool,
            worker_threads: threads,
            v_r: Vec::new(),
            v_g: Vec::new(),
            v_b: Vec::new(),
            v_m: Vec::new(),
            h_r: Vec::new(),
            h_g: Vec::new(),
            h_b: Vec::new(),
            h_m: Vec::new(),
            v_chrom: Vec::new(),
            h_chrom: Vec::new(),
        })
    }

    #[inline]
    pub fn worker_threads(&self) -> usize {
        self.worker_threads
    }

    pub(crate) fn ensure_light_capacity(
        &mut self,
        v_len: usize,
        h_len: usize,
        strips_x: usize,
        strips_y: usize,
    ) {
        if self.v_r.len() < v_len {
            self.v_r.resize(v_len, 0.0);
            self.v_g.resize(v_len, 0.0);
            self.v_b.resize(v_len, 0.0);
            self.v_m.resize(v_len, 0);
        }
        if self.h_r.len() < h_len {
            self.h_r.resize(h_len, 0.0);
            self.h_g.resize(h_len, 0.0);
            self.h_b.resize(h_len, 0.0);
            self.h_m.resize(h_len, 0);
        }
        if self.v_chrom.len() < strips_x {
            self.v_chrom.resize(strips_x, 0);
        }
        if self.h_chrom.len() < strips_y {
            self.h_chrom.resize(strips_y, 0);
        }
    }
}
