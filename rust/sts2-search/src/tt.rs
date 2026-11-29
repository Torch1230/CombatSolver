use crate::hash::StateHash;
use crate::spin_pool::SpinPool;
use rayon::prelude::*;
use smallvec::SmallVec;
use std::sync::atomic::{AtomicU64, AtomicU8, AtomicUsize, Ordering};

pub const TT_SHARD_COUNT: usize = 256;
const INITIAL_SHARD_SLOTS: usize = 256;
const MAX_LABELS_PER_HASH_KEY: usize = 8;
const MAX_ACTION_BYPASS_THRESHOLD: u16 = 48;

/// Compact 40-byte 11-dimensional Pareto non-dominance label matching `HotTtLabel`.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct TranspositionLabel {
    pub forced_used_mask: u64,
    pub score: f64,
    pub cumulative_player_hp_lost: i32,
    pub potion_strategic_cost: i16,
    pub future_sold_hp: i16,
    pub death_save_hp_restored: i16,
    pub action_count: u16,
    pub potion_count: u8,
    pub optional_paid_potion_count: u8,
    pub alchemize_count: u8,
    pub death_save_use_count: u8,
    pub has_explicit_potion: bool,
}

const _: () = assert!(std::mem::size_of::<TranspositionLabel>() <= 40);

impl TranspositionLabel {
    #[inline]
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        forced_used_mask: u64,
        death_save_use_count: i32,
        potion_count: u16,
        potion_strategic_cost: i32,
        future_sold_hp: i32,
        cumulative_player_hp_lost: i32,
        action_count: u16,
        score: f64,
    ) -> Self {
        Self {
            forced_used_mask,
            score,
            cumulative_player_hp_lost,
            potion_strategic_cost: potion_strategic_cost
                .clamp(i16::MIN as i32, i16::MAX as i32) as i16,
            future_sold_hp: future_sold_hp.clamp(i16::MIN as i32, i16::MAX as i32) as i16,
            death_save_hp_restored: 0,
            action_count,
            potion_count: potion_count.min(u8::MAX as u16) as u8,
            optional_paid_potion_count: 0,
            alchemize_count: 0,
            death_save_use_count: death_save_use_count.clamp(0, u8::MAX as i32) as u8,
            has_explicit_potion: potion_count > 0,
        }
    }

    #[inline]
    pub const fn with_details(
        mut self,
        has_explicit_potion: bool,
        optional_paid_potion_count: u8,
        alchemize_count: u8,
        death_save_hp_restored: i16,
    ) -> Self {
        self.has_explicit_potion = has_explicit_potion;
        self.optional_paid_potion_count = optional_paid_potion_count;
        self.alchemize_count = alchemize_count;
        self.death_save_hp_restored = death_save_hp_restored;
        self
    }

    #[inline]
    pub fn dominates(&self, other: &Self) -> bool {
        (self.forced_used_mask & other.forced_used_mask) == other.forced_used_mask
            && (!other.has_explicit_potion || self.has_explicit_potion)
            && self.potion_count <= other.potion_count
            && self.optional_paid_potion_count <= other.optional_paid_potion_count
            && self.potion_strategic_cost <= other.potion_strategic_cost
            && self.alchemize_count >= other.alchemize_count
            && self.death_save_use_count <= other.death_save_use_count
            && self.death_save_hp_restored <= other.death_save_hp_restored
            && self.cumulative_player_hp_lost <= other.cumulative_player_hp_lost
            && self.score >= other.score
            && (self.action_count <= other.action_count
                || (self.score > other.score && self.action_count <= MAX_ACTION_BYPASS_THRESHOLD))
    }

    /// Sound score-independent dominance check for identical non-terminal `BattleState` entries.
    /// When `optional_paid_potion_count == 0` or matches `other` with `potion_strategic_cost <=`,
    /// `net_potion_cost_centi(self) <= net_potion_cost_centi(other)` holds identically on the same
    /// state, and `action_count <= other.action_count` guarantees `self.score >= other.score`.
    #[inline]
    pub fn dominates_without_score(&self, other: &Self) -> bool {
        (self.forced_used_mask & other.forced_used_mask) == other.forced_used_mask
            && (!other.has_explicit_potion || self.has_explicit_potion)
            && self.potion_count <= other.potion_count
            && (self.optional_paid_potion_count == 0
                || self.optional_paid_potion_count == other.optional_paid_potion_count)
            && self.potion_strategic_cost <= other.potion_strategic_cost
            && self.alchemize_count >= other.alchemize_count
            && self.death_save_use_count <= other.death_save_use_count
            && self.death_save_hp_restored <= other.death_save_hp_restored
            && self.cumulative_player_hp_lost <= other.cumulative_player_hp_lost
            && self.action_count <= other.action_count
    }

    /// 链满时决定保留优先级的比较器：`Less` 表示 `self` 更值得保留，`Greater` 表示更应被淘汰。
    #[inline]
    pub fn cmp_retention_priority(&self, other: &Self) -> std::cmp::Ordering {
        self.death_save_use_count
            .cmp(&other.death_save_use_count)
            .then_with(|| self.potion_count.cmp(&other.potion_count))
            .then_with(|| {
                self.optional_paid_potion_count
                    .cmp(&other.optional_paid_potion_count)
            })
            .then_with(|| self.potion_strategic_cost.cmp(&other.potion_strategic_cost))
            .then_with(|| {
                self.cumulative_player_hp_lost
                    .cmp(&other.cumulative_player_hp_lost)
            })
            .then_with(|| other.score.total_cmp(&self.score))
    }
}

/// Inline single-label Pareto frontier with `SmallVec` tail for rare multi-label states.
#[derive(Clone, Debug)]
pub struct TranspositionFrontier {
    single: TranspositionLabel,
    tail: SmallVec<[TranspositionLabel; 2]>,
    has_tail: bool,
}

impl TranspositionFrontier {
    #[inline]
    pub fn new(first: TranspositionLabel) -> Self {
        Self {
            single: first,
            tail: SmallVec::new(),
            has_tail: false,
        }
    }

    #[inline]
    pub fn is_dominated_by(&self, next: &TranspositionLabel) -> bool {
        if !self.has_tail {
            return self.single.dominates(next);
        }
        self.tail.iter().any(|cur| cur.dominates(next))
    }

    #[inline]
    pub fn try_accept(&mut self, next: TranspositionLabel) -> bool {
        if !self.has_tail {
            if self.single.dominates(&next) {
                return false;
            }
            if next.dominates(&self.single) {
                self.single = next;
                return true;
            }
            self.tail.push(self.single);
            self.tail.push(next);
            self.has_tail = true;
            return true;
        }

        for cur in &self.tail {
            if cur.dominates(&next) {
                return false;
            }
        }
        self.tail.retain(|cur| !next.dominates(cur));
        if self.tail.len() >= MAX_LABELS_PER_HASH_KEY {
            let mut worst_idx = 0usize;
            for i in 1..self.tail.len() {
                if self.tail[i].cmp_retention_priority(&self.tail[worst_idx])
                    == std::cmp::Ordering::Greater
                {
                    worst_idx = i;
                }
            }
            if next.cmp_retention_priority(&self.tail[worst_idx]) == std::cmp::Ordering::Less {
                self.tail[worst_idx] = next;
            }
            return true;
        }
        self.tail.push(next);
        if self.tail.len() == 1 {
            self.single = self.tail[0];
            self.tail.clear();
            self.has_tail = false;
        }
        true
    }
}

#[derive(Clone, Copy, Debug)]
#[repr(C, align(64))]
struct TtSlot {
    hash: StateHash,
    single: TranspositionLabel,
    generation: u32,
    overflow_idx: u32,
}

const _: () = {
    assert!(std::mem::size_of::<TtSlot>() == 64);
    assert!(std::mem::align_of::<TtSlot>() == 64);
};

impl TtSlot {
    #[inline(always)]
    const fn empty() -> Self {
        Self {
            hash: StateHash(0),
            single: TranspositionLabel {
                forced_used_mask: 0,
                score: 0.0,
                cumulative_player_hp_lost: 0,
                potion_strategic_cost: 0,
                future_sold_hp: 0,
                death_save_hp_restored: 0,
                action_count: 0,
                potion_count: 0,
                optional_paid_potion_count: 0,
                alchemize_count: 0,
                death_save_use_count: 0,
                has_explicit_potion: false,
            },
            generation: 0,
            overflow_idx: u32::MAX,
        }
    }
}

/// Outcome of probing a shard before computing heuristic evaluation.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum TtPreProbe {
    /// Key is absent from the read-only wave TT; no post-eval probe is needed.
    Miss,
    /// Key is already strictly dominated without needing `score`; skip evaluation.
    Dominated,
    /// Key exists in TT, but exact `score` is required to finalize dominance.
    NeedsScore,
}

#[derive(Debug)]
pub struct TtShard {
    slots: Vec<TtSlot>,
    mask: usize,
    overflow: Vec<SmallVec<[TranspositionLabel; 2]>>,
    active_entries: usize,
}

impl Default for TtShard {
    fn default() -> Self {
        Self {
            slots: vec![TtSlot::empty(); INITIAL_SHARD_SLOTS],
            mask: INITIAL_SHARD_SLOTS - 1,
            overflow: Vec::new(),
            active_entries: 0,
        }
    }
}

impl TtShard {
    fn clear_all(&mut self, max_kept_slots: usize) {
        self.active_entries = 0;
        self.overflow.clear();
        if self.slots.len() > max_kept_slots {
            self.slots.resize(INITIAL_SHARD_SLOTS, TtSlot::empty());
            self.slots.shrink_to(INITIAL_SHARD_SLOTS);
            self.mask = INITIAL_SHARD_SLOTS - 1;
        }
        for slot in &mut self.slots {
            slot.generation = 0;
        }
    }

    #[cold]
    #[inline(never)]
    fn grow(&mut self, generation: u32) {
        let new_len = (self.slots.len() * 2).max(INITIAL_SHARD_SLOTS);
        let new_mask = new_len - 1;
        let mut new_slots = vec![TtSlot::empty(); new_len];
        for &slot in &self.slots {
            if slot.generation != generation {
                continue;
            }
            let mut idx = (slot.hash.0 as usize) & new_mask;
            while new_slots[idx].generation != 0 {
                idx = (idx + 1) & new_mask;
            }
            new_slots[idx] = slot;
        }
        self.slots = new_slots;
        self.mask = new_mask;
    }

    /// Soft-prefetches the TT bucket for `hash` into L1 cache.
    #[inline(always)]
    pub fn prefetch(&self, hash: StateHash) {
        #[cfg(target_arch = "x86_64")]
        {
            let idx = (hash.0 as usize) & self.mask;
            // SAFETY: `idx < self.slots.len()` because `self.mask == self.slots.len() - 1` (power of 2).
            unsafe {
                let ptr = self.slots.as_ptr().add(idx).cast::<i8>();
                std::arch::x86_64::_mm_prefetch(ptr, std::arch::x86_64::_MM_HINT_T0);
            }
        }
        #[cfg(not(target_arch = "x86_64"))]
        {
            let _ = hash;
        }
    }

    #[inline]
    pub fn probe_pre_eval(
        &self,
        generation: u32,
        hash: StateHash,
        pre_label: &TranspositionLabel,
    ) -> TtPreProbe {
        let mut idx = (hash.0 as usize) & self.mask;
        loop {
            let slot = &self.slots[idx];
            if slot.generation != generation {
                return TtPreProbe::Miss;
            }
            if slot.hash == hash {
                let dom = if slot.overflow_idx == u32::MAX {
                    slot.single.dominates_without_score(pre_label)
                } else {
                    self.overflow[slot.overflow_idx as usize]
                        .iter()
                        .any(|cur| cur.dominates_without_score(pre_label))
                };
                return if dom {
                    TtPreProbe::Dominated
                } else {
                    TtPreProbe::NeedsScore
                };
            }
            idx = (idx + 1) & self.mask;
        }
    }

    #[inline]
    pub fn probe_dominated(
        &self,
        generation: u32,
        hash: StateHash,
        label: &TranspositionLabel,
    ) -> bool {
        let mut idx = (hash.0 as usize) & self.mask;
        loop {
            let slot = &self.slots[idx];
            if slot.generation != generation {
                return false;
            }
            if slot.hash == hash {
                return if slot.overflow_idx == u32::MAX {
                    slot.single.dominates(label)
                } else {
                    self.overflow[slot.overflow_idx as usize]
                        .iter()
                        .any(|cur| cur.dominates(label))
                };
            }
            idx = (idx + 1) & self.mask;
        }
    }

    pub fn try_insert(
        &mut self,
        generation: u32,
        entry_limit_per_shard: usize,
        hash: StateHash,
        label: TranspositionLabel,
    ) -> bool {
        let mut idx = (hash.0 as usize) & self.mask;
        loop {
            let slot = &mut self.slots[idx];
            if slot.generation != generation {
                break;
            }
            if slot.hash == hash {
                if slot.overflow_idx == u32::MAX {
                    if slot.single.dominates(&label) {
                        return false;
                    }
                    if label.dominates(&slot.single) {
                        slot.single = label;
                        return true;
                    }
                    let ov_idx = self.overflow.len() as u32;
                    self.overflow.push(smallvec::smallvec![slot.single, label]);
                    slot.overflow_idx = ov_idx;
                    return true;
                }
                let tail = &mut self.overflow[slot.overflow_idx as usize];
                for cur in tail.iter() {
                    if cur.dominates(&label) {
                        return false;
                    }
                }
                tail.retain(|cur| !label.dominates(cur));
                if tail.len() >= MAX_LABELS_PER_HASH_KEY {
                    let mut worst_idx = 0usize;
                    for i in 1..tail.len() {
                        if tail[i].cmp_retention_priority(&tail[worst_idx])
                            == std::cmp::Ordering::Greater
                        {
                            worst_idx = i;
                        }
                    }
                    if label.cmp_retention_priority(&tail[worst_idx])
                        == std::cmp::Ordering::Less
                    {
                        tail[worst_idx] = label;
                    }
                    return true;
                }
                tail.push(label);
                if tail.len() == 1 {
                    slot.single = tail[0];
                    slot.overflow_idx = u32::MAX;
                    tail.clear();
                }
                return true;
            }
            idx = (idx + 1) & self.mask;
        }

        if self.active_entries >= entry_limit_per_shard {
            return true;
        }

        if (self.active_entries + 1) * 8 >= self.slots.len() * 5 {
            self.grow(generation);
            idx = (hash.0 as usize) & self.mask;
            while self.slots[idx].generation == generation {
                idx = (idx + 1) & self.mask;
            }
        }

        self.slots[idx] = TtSlot {
            hash,
            single: label,
            generation,
            overflow_idx: u32::MAX,
        };
        self.active_entries += 1;
        true
    }
}

/// 256-sharded Pareto Transposition Table with O(1) generation reset keyed by 128-bit `StateHash`.
#[derive(Debug)]
pub struct ShardedParetoTT {
    shards: Vec<TtShard>,
    generation: u32,
    entry_limit_per_shard: usize,
    pub branches_pruned: u64,
}

impl ShardedParetoTT {
    pub fn new(total_entry_limit: usize) -> Self {
        let mut shards = Vec::with_capacity(TT_SHARD_COUNT);
        for _ in 0..TT_SHARD_COUNT {
            shards.push(TtShard::default());
        }
        let per_shard = (total_entry_limit / TT_SHARD_COUNT).max(64);
        Self {
            shards,
            generation: 1,
            entry_limit_per_shard: per_shard,
            branches_pruned: 0,
        }
    }

    #[inline]
    pub fn set_entry_limit(&mut self, total_entry_limit: usize) {
        self.entry_limit_per_shard = (total_entry_limit / TT_SHARD_COUNT).max(64);
    }

    #[inline]
    pub fn generation(&self) -> u32 {
        self.generation
    }

    /// O(1) pass reset via generation bump (shrinks oversized tables back to initial size).
    pub fn reset_generation(&mut self) {
        let max_kept_slots = (self.entry_limit_per_shard * 4)
            .next_power_of_two()
            .max(INITIAL_SHARD_SLOTS);
        if self.generation == u32::MAX {
            self.generation = 1;
            for shard in &mut self.shards {
                shard.clear_all(max_kept_slots);
            }
            return;
        }
        self.generation += 1;
        for shard in &mut self.shards {
            shard.active_entries = 0;
            shard.overflow.clear();
            if shard.slots.len() > max_kept_slots {
                shard.slots.resize(INITIAL_SHARD_SLOTS, TtSlot::empty());
                shard.slots.shrink_to(INITIAL_SHARD_SLOTS);
                shard.mask = INITIAL_SHARD_SLOTS - 1;
            }
        }
    }

    pub fn clear_and_shrink_idle(&mut self) {
        self.branches_pruned = 0;
        self.generation = 1;
        for shard in &mut self.shards {
            shard.clear_all(4096);
            shard.overflow.shrink_to(0);
        }
    }

    /// Soft-prefetches the shard TT bucket for `hash` into L1 cache.
    #[inline(always)]
    pub fn prefetch(&self, hash: StateHash) {
        self.shards[hash.shard_index()].prefetch(hash);
    }

    /// Lock-free read-only probe against committed entries in the current generation.
    #[inline]
    pub fn probe_pre_eval(
        &self,
        hash: StateHash,
        pre_label: &TranspositionLabel,
    ) -> TtPreProbe {
        let shard = &self.shards[hash.shard_index()];
        shard.probe_pre_eval(self.generation, hash, pre_label)
    }

    #[inline]
    pub fn probe_dominated(&self, hash: StateHash, label: &TranspositionLabel) -> bool {
        let shard = &self.shards[hash.shard_index()];
        shard.probe_dominated(self.generation, hash, label)
    }

    /// Inserts a single candidate sequentially into the shard for `hash`.
    #[inline]
    pub fn try_insert_single(&mut self, hash: StateHash, label: TranspositionLabel) -> bool {
        let shard = &mut self.shards[hash.shard_index()];
        let accepted = shard.try_insert(
            self.generation,
            self.entry_limit_per_shard,
            hash,
            label,
        );
        if !accepted {
            self.branches_pruned += 1;
        }
        accepted
    }

    pub fn insert_sharded_batch_atomic_flags(
        &mut self,
        shard_buckets: &mut [Vec<(usize, StateHash, TranspositionLabel)>],
        is_parallel: bool,
        accepted_flags: &[AtomicU8],
    ) {
        let generation = self.generation;
        let cap = self.entry_limit_per_shard;

        for f in accepted_flags {
            f.store(0, Ordering::Relaxed);
        }
        if is_parallel {
            let pruned_total: u64 = self
                .shards
                .par_iter_mut()
                .zip(shard_buckets.par_iter_mut())
                .map(|(shard, items)| {
                    if items.is_empty() {
                        return 0u64;
                    }
                    let len = items.len();
                    let mut pruned = 0u64;
                    for (idx, &(sort_idx, hash, label)) in items.iter().enumerate() {
                        if idx + 4 < len {
                            shard.prefetch(items[idx + 4].1);
                        }
                        if shard.try_insert(generation, cap, hash, label) {
                            accepted_flags[sort_idx].store(1, Ordering::Relaxed);
                        } else {
                            pruned += 1;
                        }
                    }
                    items.clear();
                    pruned
                })
                .sum();
            self.branches_pruned += pruned_total;
        } else {
            for (shard, items) in self.shards.iter_mut().zip(shard_buckets.iter_mut()) {
                let len = items.len();
                for (idx, &(sort_idx, hash, label)) in items.iter().enumerate() {
                    if idx + 4 < len {
                        shard.prefetch(items[idx + 4].1);
                    }
                    if shard.try_insert(generation, cap, hash, label) {
                        accepted_flags[sort_idx].store(1, Ordering::Relaxed);
                    } else {
                        self.branches_pruned += 1;
                    }
                }
                items.clear();
            }
        }
    }

    pub fn insert_sharded_batch_atomic_flags_on_pool(
        &mut self,
        shard_buckets: &mut [Vec<(usize, StateHash, TranspositionLabel)>],
        pool: Option<&SpinPool>,
        accepted_flags: &[AtomicU8],
    ) {
        let Some(pool) = pool.filter(|p| p.num_threads() > 1) else {
            self.insert_sharded_batch_atomic_flags(shard_buckets, false, accepted_flags);
            return;
        };
        let generation = self.generation;
        let cap = self.entry_limit_per_shard;
        for f in accepted_flags {
            f.store(0, Ordering::Relaxed);
        }
        let n_shards = self.shards.len().min(shard_buckets.len());
        let shards_base = self.shards.as_mut_ptr() as usize;
        let buckets_base = shard_buckets.as_mut_ptr() as usize;
        let next_group = AtomicUsize::new(0);
        let pruned_total = AtomicU64::new(0);
        let groups = (n_shards + 15) / 16;
        let workers = pool.num_threads().min(groups);
        pool.dispatch_indexed(workers, |_| {
            let mut local_pruned = 0u64;
            loop {
                let g = next_group.fetch_add(1, Ordering::Relaxed);
                if g >= groups {
                    break;
                }
                let s_start = g * 16;
                let s_end = (s_start + 16).min(n_shards);
                for s_idx in s_start..s_end {
                    // SAFETY: Each `g` owns a disjoint slice `s_start..s_end` of `shards` and `shard_buckets`.
                    let shard = unsafe { &mut *(shards_base as *mut TtShard).add(s_idx) };
                    let items = unsafe {
                        &mut *(buckets_base as *mut Vec<(usize, StateHash, TranspositionLabel)>)
                            .add(s_idx)
                    };
                    if items.is_empty() {
                        continue;
                    }
                    let len = items.len();
                    for (idx, &(sort_idx, hash, label)) in items.iter().enumerate() {
                        if idx + 4 < len {
                            shard.prefetch(items[idx + 4].1);
                        }
                        if shard.try_insert(generation, cap, hash, label) {
                            accepted_flags[sort_idx].store(1, Ordering::Relaxed);
                        } else {
                            local_pruned += 1;
                        }
                    }
                    items.clear();
                }
            }
            if local_pruned > 0 {
                pruned_total.fetch_add(local_pruned, Ordering::Relaxed);
            }
        });
        self.branches_pruned += pruned_total.load(Ordering::Relaxed);
    }

    /// Deterministically deduplicates and inserts worker-slice candidates across 16 shard groups
    /// using `SpinPool` without Rayon scheduling overhead.
    pub fn insert_grouped_parallel_from_slices_on_pool<'a, FS, FHL>(
        &mut self,
        active_slices: &[(u32, u16, u32, u32)],
        group_accepted: &mut [Vec<u32>; 16],
        pool: &SpinPool,
        get_shards: FS,
        get_hash_label: FHL,
    ) where
        FS: Fn(usize) -> &'a [u16] + Sync,
        FHL: Fn(usize, usize) -> (StateHash, TranspositionLabel) + Sync,
    {
        debug_assert_eq!(self.shards.len(), TT_SHARD_COUNT);
        let generation = self.generation;
        let cap = self.entry_limit_per_shard;
        let shards_base = self.shards.as_mut_ptr() as usize;
        let acc_base = group_accepted.as_mut_ptr() as usize;
        let next_group = AtomicUsize::new(0);
        let pruned_total = AtomicU64::new(0);
        let workers = pool.num_threads().min(16);
        let get_shards_ref = &get_shards;
        let get_hl_ref = &get_hash_label;
        pool.dispatch_indexed(workers, |_| {
            let mut local_pruned = 0u64;
            loop {
                let g = next_group.fetch_add(1, Ordering::Relaxed);
                if g >= 16 {
                    break;
                }
                // SAFETY: Each `g` in `0..16` owns disjoint `shards[g*16..(g+1)*16]` and `group_accepted[g]`.
                let shard_group =
                    unsafe { std::slice::from_raw_parts_mut((shards_base as *mut TtShard).add(g * 16), 16) };
                let acc = unsafe { &mut *(acc_base as *mut Vec<u32>).add(g) };
                acc.clear();
                let g_u16 = g as u16;
                let mut q: [std::mem::MaybeUninit<(usize, u32, StateHash, TranspositionLabel)>; 4] =
                    [const { std::mem::MaybeUninit::uninit() }; 4];
                let mut q_head = 0usize;
                let mut q_len = 0usize;
                for &(base_sort, w_idx, start, len) in active_slices {
                    let w = w_idx as usize;
                    let s = start as usize;
                    let sub = &get_shards_ref(w)[s..s + len as usize];
                    for (i, &sh) in sub.iter().enumerate() {
                        if (sh >> 4) == g_u16 {
                            if q_len == 4 {
                                let (ls, s_idx, h, lbl) = unsafe { q[q_head].assume_init_read() };
                                q_head = (q_head + 1) & 3;
                                q_len -= 1;
                                if shard_group[ls].try_insert(generation, cap, h, lbl) {
                                    acc.push(s_idx);
                                } else {
                                    local_pruned += 1;
                                }
                            }
                            let local_s = (sh & 15) as usize;
                            let (hash, label) = get_hl_ref(w, s + i);
                            shard_group[local_s].prefetch(hash);
                            q[(q_head + q_len) & 3].write((
                                local_s,
                                base_sort + i as u32,
                                hash,
                                label,
                            ));
                            q_len += 1;
                        }
                    }
                }
                while q_len > 0 {
                    let (ls, s_idx, h, lbl) = unsafe { q[q_head].assume_init_read() };
                    q_head = (q_head + 1) & 3;
                    q_len -= 1;
                    if shard_group[ls].try_insert(generation, cap, h, lbl) {
                        acc.push(s_idx);
                    } else {
                        local_pruned += 1;
                    }
                }
            }
            if local_pruned > 0 {
                pruned_total.fetch_add(local_pruned, Ordering::Relaxed);
            }
        });
        self.branches_pruned += pruned_total.load(Ordering::Relaxed);
    }

    /// Deterministically deduplicates and inserts worker-slice candidates across 16 shard groups
    /// without building a main-thread scatter table.
    pub fn insert_grouped_parallel_from_slices<'a, FS, FHL>(
        &mut self,
        active_slices: &[(u32, u16, u32, u32)],
        group_accepted: &mut [Vec<u32>; 16],
        get_shards: FS,
        get_hash_label: FHL,
    ) where
        FS: Fn(usize) -> &'a [u16] + Sync,
        FHL: Fn(usize, usize) -> (StateHash, TranspositionLabel) + Sync,
    {
        let generation = self.generation;
        let cap = self.entry_limit_per_shard;
        let pruned_total: u64 = self
            .shards
            .par_chunks_mut(16)
            .enumerate()
            .zip(group_accepted.par_iter_mut())
            .map(|((g, shard_group), acc)| {
                acc.clear();
                let g_u16 = g as u16;
                let mut pruned = 0u64;
                let mut q: [std::mem::MaybeUninit<(usize, u32, StateHash, TranspositionLabel)>; 4] =
                    [const { std::mem::MaybeUninit::uninit() }; 4];
                let mut q_head = 0usize;
                let mut q_len = 0usize;
                for &(base_sort, w_idx, start, len) in active_slices {
                    let w = w_idx as usize;
                    let s = start as usize;
                    let sub = &get_shards(w)[s..s + len as usize];
                    for (i, &sh) in sub.iter().enumerate() {
                        if (sh >> 4) == g_u16 {
                            if q_len == 4 {
                                let (ls, s_idx, h, lbl) = unsafe { q[q_head].assume_init_read() };
                                q_head = (q_head + 1) & 3;
                                q_len -= 1;
                                if shard_group[ls].try_insert(generation, cap, h, lbl) {
                                    acc.push(s_idx);
                                } else {
                                    pruned += 1;
                                }
                            }
                            let local_s = (sh & 15) as usize;
                            let (hash, label) = get_hash_label(w, s + i);
                            shard_group[local_s].prefetch(hash);
                            q[(q_head + q_len) & 3].write((
                                local_s,
                                base_sort + i as u32,
                                hash,
                                label,
                            ));
                            q_len += 1;
                        }
                    }
                }
                while q_len > 0 {
                    let (ls, s_idx, h, lbl) = unsafe { q[q_head].assume_init_read() };
                    q_head = (q_head + 1) & 3;
                    q_len -= 1;
                    if shard_group[ls].try_insert(generation, cap, h, lbl) {
                        acc.push(s_idx);
                    } else {
                        pruned += 1;
                    }
                }
                pruned
            })
            .sum();
        self.branches_pruned += pruned_total;
    }

    /// Deterministically inserts shard-bucketed candidates across all 256 shards and writes
    /// acceptance decisions into `accepted_flags[sort_idx]`, draining `shard_buckets` in-place.
    /// Each shard's items MUST already be sorted by `(parent_rank, action_ord, choice_ord)`!
    pub fn insert_sharded_batch_flags(
        &mut self,
        shard_buckets: &mut [Vec<(usize, StateHash, TranspositionLabel)>],
        shard_accepted: &mut [Vec<usize>],
        is_parallel: bool,
        accepted_flags: &mut [bool],
    ) {
        let generation = self.generation;
        let cap = self.entry_limit_per_shard;

        accepted_flags.fill(false);
        if is_parallel {
            let pruned_total: u64 = self
                .shards
                .par_iter_mut()
                .zip(shard_buckets.par_iter_mut())
                .zip(shard_accepted.par_iter_mut())
                .map(|((shard, items), acc)| {
                    acc.clear();
                    if items.is_empty() {
                        return 0u64;
                    }
                    let len = items.len();
                    let mut pruned = 0u64;
                    for (idx, &(sort_idx, hash, label)) in items.iter().enumerate() {
                        if idx + 4 < len {
                            shard.prefetch(items[idx + 4].1);
                        }
                        if shard.try_insert(generation, cap, hash, label) {
                            acc.push(sort_idx);
                        } else {
                            pruned += 1;
                        }
                    }
                    items.clear();
                    pruned
                })
                .sum();
            self.branches_pruned += pruned_total;
            for acc in shard_accepted.iter_mut() {
                for sort_idx in acc.drain(..) {
                    accepted_flags[sort_idx] = true;
                }
            }
        } else {
            for (shard, items) in self.shards.iter_mut().zip(shard_buckets.iter_mut()) {
                let len = items.len();
                for (idx, &(sort_idx, hash, label)) in items.iter().enumerate() {
                    if idx + 4 < len {
                        shard.prefetch(items[idx + 4].1);
                    }
                    if shard.try_insert(generation, cap, hash, label) {
                        accepted_flags[sort_idx] = true;
                    } else {
                        self.branches_pruned += 1;
                    }
                }
                items.clear();
            }
        }
    }

    /// Zero-allocation in-place variant of `insert_sharded_batch_reused` reusing `shard_accepted`
    /// scratch buffers across waves and passes.
    /// Each shard's items MUST already be sorted by `(parent_rank, action_ord, choice_ord)`!
    pub fn insert_sharded_batch_in_place<T: Send>(
        &mut self,
        shard_buckets: &mut [Vec<(usize, StateHash, TranspositionLabel, T)>],
        shard_accepted: &mut [Vec<(usize, T)>],
        is_parallel: bool,
        out: &mut Vec<(usize, T)>,
    ) {
        let generation = self.generation;
        let cap = self.entry_limit_per_shard;

        out.clear();
        if is_parallel {
            let pruned_total: u64 = self
                .shards
                .par_iter_mut()
                .zip(shard_buckets.par_iter_mut())
                .zip(shard_accepted.par_iter_mut())
                .map(|((shard, items), acc)| {
                    acc.clear();
                    if items.is_empty() {
                        return 0u64;
                    }
                    let mut pruned = 0u64;
                    for (sort_idx, hash, label, payload) in items.drain(..) {
                        if shard.try_insert(generation, cap, hash, label) {
                            acc.push((sort_idx, payload));
                        } else {
                            pruned += 1;
                        }
                    }
                    pruned
                })
                .sum();
            self.branches_pruned += pruned_total;
            for acc in shard_accepted.iter_mut() {
                out.extend(acc.drain(..));
            }
        } else {
            for (shard, items) in self.shards.iter_mut().zip(shard_buckets.iter_mut()) {
                for (sort_idx, hash, label, payload) in items.drain(..) {
                    if shard.try_insert(generation, cap, hash, label) {
                        out.push((sort_idx, payload));
                    } else {
                        self.branches_pruned += 1;
                    }
                }
            }
        }
        out.sort_unstable_by_key(|(idx, _)| *idx);
    }

    /// Deterministically deduplicates and inserts shard-bucketed candidates in parallel across all 256 shards,
    /// draining `shard_buckets` in-place and appending accepted `(sort_idx, T)` items into `out` (then sorting `out`).
    /// Each shard's items MUST already be sorted by `(parent_rank, action_ord, choice_ord)`!
    pub fn insert_sharded_batch_reused<T>(
        &mut self,
        shard_buckets: &mut [Vec<(usize, StateHash, TranspositionLabel, T)>],
        is_parallel: bool,
        out: &mut Vec<(usize, T)>,
    ) where
        T: Send,
    {
        let generation = self.generation;
        let cap = self.entry_limit_per_shard;

        out.clear();
        if is_parallel {
            let shard_outputs: Vec<(Vec<(usize, T)>, u64)> = self
                .shards
                .par_iter_mut()
                .zip(shard_buckets.par_iter_mut())
                .map(|(shard, items)| {
                    if items.is_empty() {
                        return (Vec::new(), 0u64);
                    }
                    let mut accepted = Vec::with_capacity(items.len());
                    let mut pruned = 0u64;
                    for (sort_idx, hash, label, payload) in items.drain(..) {
                        if shard.try_insert(generation, cap, hash, label) {
                            accepted.push((sort_idx, payload));
                        } else {
                            pruned += 1;
                        }
                    }
                    (accepted, pruned)
                })
                .collect();
            for (mut acc, pruned) in shard_outputs {
                self.branches_pruned += pruned;
                out.append(&mut acc);
            }
        } else {
            for (shard, items) in self.shards.iter_mut().zip(shard_buckets.iter_mut()) {
                for (sort_idx, hash, label, payload) in items.drain(..) {
                    if shard.try_insert(generation, cap, hash, label) {
                        out.push((sort_idx, payload));
                    } else {
                        self.branches_pruned += 1;
                    }
                }
            }
        }
        out.sort_unstable_by_key(|(idx, _)| *idx);
    }

    /// Deterministically deduplicates and inserts shard-bucketed candidates in parallel across all 256 shards.
    /// Each shard's items MUST already be sorted by `(parent_rank, action_ord, choice_ord)`!
    pub fn insert_sharded_batch<T, F>(
        &mut self,
        mut shard_buckets: Vec<Vec<(usize, StateHash, TranspositionLabel, T)>>,
        is_parallel: bool,
        mut on_pruned: F,
    ) -> Vec<(usize, T)>
    where
        T: Send,
        F: FnMut(usize),
    {
        let before = self.branches_pruned;
        let mut total_accepted = Vec::new();
        self.insert_sharded_batch_reused(&mut shard_buckets, is_parallel, &mut total_accepted);
        let pruned_delta = (self.branches_pruned - before) as usize;
        if pruned_delta > 0 {
            on_pruned(pruned_delta);
        }
        total_accepted
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn mk_hash(tag: u64) -> StateHash {
        let mut z = tag.wrapping_add(0x9E37_79B9_7F4A_7C15);
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        let lo = z ^ (z >> 31);
        let hi = lo.wrapping_mul(0x9E37_79B9_7F4A_7C15).rotate_left(17);
        StateHash::from_parts(hi, lo)
    }

    #[test]
    fn open_addressed_generation_reset_and_grow_preserve_parity() {
        let mut tt = ShardedParetoTT::new(65_536);
        let base_label = TranspositionLabel::new(0, 0, 0, 0, 0, 5, 1, 100.0);
        let worse_label = TranspositionLabel::new(0, 0, 0, 0, 0, 10, 2, 50.0);
        let better_label = TranspositionLabel::new(0, 0, 0, 0, 0, 2, 1, 150.0);
        let trade_label = TranspositionLabel::new(0, 0, 1, 5, 0, 0, 2, 200.0);

        let mut inserted_hashes = Vec::new();
        for i in 0..4000u64 {
            let h = mk_hash(i);
            assert!(tt.try_insert_single(h, base_label));
            assert!(tt.probe_dominated(h, &worse_label));
            inserted_hashes.push(h);
        }

        // Non-dominated tradeoff enters overflow, dominated is rejected
        let sample = inserted_hashes[17];
        assert!(!tt.try_insert_single(sample, worse_label));
        assert!(tt.try_insert_single(sample, trade_label));
        assert!(tt.probe_dominated(sample, &trade_label));
        assert!(tt.try_insert_single(sample, better_label));

        // After generation reset, stale entries behave empty on probe and accept fresh inserts
        tt.reset_generation();
        for &h in &inserted_hashes[..32] {
            assert!(!tt.probe_dominated(h, &worse_label));
            assert!(tt.try_insert_single(h, worse_label));
            assert!(tt.probe_dominated(h, &worse_label));
            assert!(!tt.probe_dominated(h, &better_label));
        }
    }

    #[test]
    fn insert_sharded_batch_flags_matches_sequential_order() {
        let mut tt_seq = ShardedParetoTT::new(65_536);
        let mut tt_par = ShardedParetoTT::new(65_536);

        let mut items = Vec::new();
        for i in 0..512usize {
            let h = mk_hash((i as u64) % 90);
            let hp_loss = (i % 7) as i32;
            let score = ((i * 19) % 100) as f64;
            let pot = ((i / 13) % 2) as u16;
            let label = TranspositionLabel::new(0, 0, pot, pot as i32 * 5, 0, hp_loss, 1, score);
            items.push((i, h, label));
        }

        let seq_flags: Vec<bool> = items
            .iter()
            .map(|&(_, h, l)| tt_seq.try_insert_single(h, l))
            .collect();

        let mut buckets: Vec<Vec<(usize, StateHash, TranspositionLabel)>> =
            (0..TT_SHARD_COUNT).map(|_| Vec::new()).collect();
        let mut accepted_bufs: Vec<Vec<usize>> =
            (0..TT_SHARD_COUNT).map(|_| Vec::new()).collect();
        for &(sort_idx, h, l) in &items {
            buckets[h.shard_index()].push((sort_idx, h, l));
        }
        let mut par_flags = vec![false; items.len()];
        tt_par.insert_sharded_batch_flags(&mut buckets, &mut accepted_bufs, true, &mut par_flags);

        assert_eq!(seq_flags, par_flags);
        assert_eq!(tt_seq.branches_pruned, tt_par.branches_pruned);

        let mut tt_atomic = ShardedParetoTT::new(65_536);
        let mut atomic_buckets: Vec<Vec<(usize, StateHash, TranspositionLabel)>> =
            (0..TT_SHARD_COUNT).map(|_| Vec::new()).collect();
        for &(sort_idx, h, l) in &items {
            atomic_buckets[h.shard_index()].push((sort_idx, h, l));
        }
        let atomic_flags: Vec<AtomicU8> = (0..items.len()).map(|_| AtomicU8::new(0)).collect();
        tt_atomic.insert_sharded_batch_atomic_flags(&mut atomic_buckets, true, &atomic_flags);
        let atomic_bools: Vec<bool> = atomic_flags
            .iter()
            .map(|f| f.load(Ordering::Relaxed) != 0)
            .collect();
        assert_eq!(seq_flags, atomic_bools);
        assert_eq!(tt_seq.branches_pruned, tt_atomic.branches_pruned);
    }

    #[test]
    fn insert_grouped_parallel_from_slices_matches_single() {
        let mut tt_seq = ShardedParetoTT::new(65_536);
        let mut tt_grp = ShardedParetoTT::new(65_536);

        let mut worker_items: [Vec<(StateHash, TranspositionLabel)>; 3] =
            [Vec::new(), Vec::new(), Vec::new()];
        let mut worker_shards: [Vec<u16>; 3] = [Vec::new(), Vec::new(), Vec::new()];
        let mut active_slices: Vec<(u32, u16, u32, u32)> = Vec::new();
        let mut seq_expected: Vec<bool> = Vec::new();
        let mut total = 0usize;

        for slice_idx in 0..8usize {
            let w = slice_idx % 3;
            let start = worker_items[w].len();
            let len = 80 + slice_idx * 7;
            active_slices.push((total as u32, w as u16, start as u32, len as u32));
            for j in 0..len {
                let idx = total + j;
                let h = mk_hash((idx as u64) % 95);
                let is_terminal = idx % 17 == 0;
                let hp_loss = (idx % 9) as i32;
                let score = ((idx * 23) % 100) as f64;
                let pot = ((idx / 11) % 3) as u16;
                let label =
                    TranspositionLabel::new(0, 0, pot, pot as i32 * 5, 0, hp_loss, 1, score);
                worker_items[w].push((h, label));
                worker_shards[w].push(if is_terminal {
                    u16::MAX
                } else {
                    h.shard_index() as u16
                });
                let ok = is_terminal || tt_seq.try_insert_single(h, label);
                seq_expected.push(ok);
            }
            total += len;
        }

        let mut group_accepted: Box<[Vec<u32>; 16]> =
            Box::new(std::array::from_fn(|_| Vec::new()));
        tt_grp.insert_grouped_parallel_from_slices(
            &active_slices,
            &mut group_accepted,
            |w| worker_shards[w].as_slice(),
            |w, c| worker_items[w][c],
        );

        let mut got = vec![false; total];
        for acc in group_accepted.iter() {
            for &idx in acc {
                got[idx as usize] = true;
            }
        }
        for &(base, w, start, len) in &active_slices {
            for i in 0..len as usize {
                if worker_shards[w as usize][start as usize + i] == u16::MAX {
                    got[base as usize + i] = true;
                }
            }
        }
        assert_eq!(seq_expected, got);
        assert_eq!(tt_seq.branches_pruned, tt_grp.branches_pruned);
    }

    #[test]
    fn dominates_enforces_11_dim_parity_and_48_action_bypass_cap() {
        let base = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 10, 100.0)
            .with_details(true, 1, 2, 0);

        // Strictly better score with action_count <= 48 dominates higher action_count (within bypass cap)
        let better_48 = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 48, 200.0)
            .with_details(true, 1, 2, 0);
        assert!(better_48.dominates(&base));

        // action_count == 49 > MAX_ACTION_BYPASS_THRESHOLD (48) CANNOT dominate slower-score shorter path
        let blocked_49 = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 49, 200.0)
            .with_details(true, 1, 2, 0);
        assert!(!blocked_49.dominates(&base));

        // Equal score requires action_count <= other.action_count
        let tie_score_slower = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 11, 100.0)
            .with_details(true, 1, 2, 0);
        assert!(!tie_score_slower.dominates(&base));

        // has_explicit_potion: explicit candidate cannot be dominated by non-explicit candidate
        let non_explicit = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 5, 500.0)
            .with_details(false, 1, 2, 0);
        assert!(!non_explicit.dominates(&base));
        assert!(base.dominates(
            &TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 12, 90.0).with_details(false, 1, 2, 0)
        ));

        // alchemize_count >=, optional_paid_potion_count <=, death_save_hp_restored <=
        let fewer_alch = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 10, 500.0)
            .with_details(true, 1, 1, 0);
        assert!(!fewer_alch.dominates(&base));
        let more_paid = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 10, 500.0)
            .with_details(true, 2, 2, 0);
        assert!(!more_paid.dominates(&base));
        let more_ds_hp = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 10, 500.0)
            .with_details(true, 1, 2, 5);
        assert!(!more_ds_hp.dominates(&base));
    }

    #[test]
    fn frontier_and_shard_cap_8_labels_via_retention_priority() {
        let h = mk_hash(77);
        let mut tt = ShardedParetoTT::new(1024);

        // Build 9 mutually non-dominated labels (trade off potion_count vs score):
        // i=0..=8 have potion_count = i (ascending cost -> descending priority), score = i*100 (mutually non-dominated).
        let mut labels = Vec::new();
        for i in 0..=8u16 {
            labels.push(
                TranspositionLabel::new(0, 0, i, i as i32 * 9, 0, 5, 5, (i as f64) * 100.0)
                    .with_details(i > 0, i as u8, 0, 0),
            );
        }

        // Insert labels 1..=8 (8 worst priority -> 1 best priority) -> all 8 admitted
        let mut frontier = TranspositionFrontier::new(labels[1]);
        assert!(tt.try_insert_single(h, labels[1]));
        for i in 2..=8usize {
            assert!(frontier.try_accept(labels[i]));
            assert!(tt.try_insert_single(h, labels[i]));
        }
        assert_eq!(frontier.tail.len(), 8);

        // Insert labels[0] (potion_count=0, highest retention priority!): must evict lowest priority (labels[8])
        assert!(frontier.try_accept(labels[0]));
        assert!(tt.try_insert_single(h, labels[0]));
        assert_eq!(frontier.tail.len(), 8);
        assert!(frontier.is_dominated_by(&labels[0]));
        // labels[8] was evicted so probing labels[8] is no longer dominated by exact labels[8]
        assert!(!frontier.is_dominated_by(&labels[8]));
        assert!(!tt.probe_dominated(h, &labels[8]));

        // Insert a low-priority non-dominated label (death_save_use_count=1, super high score):
        // must NOT evict any DeathSave=0 survivor and still return true (C# Admitted)!
        let low_pri = TranspositionLabel::new(0, 1, 9, 81, 0, 9, 1, 999_999.0);
        assert!(frontier.try_accept(low_pri));
        assert!(tt.try_insert_single(h, low_pri));
        assert_eq!(frontier.tail.len(), 8);
        assert!(!frontier.is_dominated_by(&low_pri));
        assert!(!tt.probe_dominated(h, &low_pri));
    }

    #[test]
    fn probe_pre_eval_miss_dominated_and_needs_score_parity() {
        let mut tt = ShardedParetoTT::new(1024);
        let h_present = mk_hash(101);
        let h_absent = mk_hash(202);

        let committed = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 6, 100.0)
            .with_details(true, 1, 1, 0);
        assert!(tt.try_insert_single(h_present, committed));

        // Absent key -> Miss (caller skips post-eval TT probe)
        assert_eq!(tt.probe_pre_eval(h_absent, &committed), TtPreProbe::Miss);

        // Worse or equal non-score dims with matching paid potion count -> Dominated pre-eval
        let dominated = TranspositionLabel::new(0b01, 0, 1, 14, 0, 6, 7, 0.0)
            .with_details(true, 1, 1, 0);
        assert_eq!(
            tt.probe_pre_eval(h_present, &dominated),
            TtPreProbe::Dominated
        );

        // Faster action_count -> NeedsScore (cannot conclude without score comparison)
        let faster = TranspositionLabel::new(0b01, 0, 1, 9, 0, 5, 5, 0.0)
            .with_details(true, 1, 1, 0);
        assert_eq!(
            tt.probe_pre_eval(h_present, &faster),
            TtPreProbe::NeedsScore
        );

        // Different nonzero optional_paid_potion_count (1 vs 2) -> NeedsScore to guard Alchemize refill credit
        let diff_paid_cnt = TranspositionLabel::new(0b01, 0, 2, 18, 0, 5, 7, 0.0)
            .with_details(true, 2, 1, 0);
        assert_eq!(
            tt.probe_pre_eval(h_present, &diff_paid_cnt),
            TtPreProbe::NeedsScore
        );

        // Zero-paid committed entry unconditionally dominates higher paid count when other dims <=
        let h_zero = mk_hash(303);
        let zero_paid = TranspositionLabel::new(0, 0, 0, 0, 0, 4, 5, 200.0)
            .with_details(false, 0, 1, 0);
        assert!(tt.try_insert_single(h_zero, zero_paid));
        let paid_worse = TranspositionLabel::new(0, 0, 2, 18, 0, 5, 6, 0.0)
            .with_details(false, 2, 1, 0);
        assert_eq!(
            tt.probe_pre_eval(h_zero, &paid_worse),
            TtPreProbe::Dominated
        );
    }
}
