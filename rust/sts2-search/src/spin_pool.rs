use parking_lot::{Condvar, Mutex};
use std::any::Any;
use std::panic::{catch_unwind, resume_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicBool, AtomicPtr, AtomicU64, AtomicUsize, Ordering};
use std::sync::Arc;
use std::thread::{self, JoinHandle};

const SPIN_ITERS_BEFORE_PARK: u32 = 16_384;
const CALLER_WAIT_SPIN_ITERS: u32 = 32_768;

#[repr(C, align(64))]
struct CachePadded<T>(T);

struct SharedDispatch {
    epoch_and_active: CachePadded<AtomicU64>,
    remaining: CachePadded<AtomicUsize>,
    sleeping: CachePadded<AtomicUsize>,
    job_fn: AtomicPtr<()>,
    job_ctx: AtomicPtr<()>,
    shutdown: AtomicBool,
    in_use: AtomicBool,
    sleep_mu: Mutex<()>,
    sleep_cv: Condvar,
    done_mu: Mutex<()>,
    done_cv: Condvar,
    caller_sleeping: AtomicBool,
    panic_slot: Mutex<Option<Box<dyn Any + Send + 'static>>>,
}

impl SharedDispatch {
    fn new() -> Self {
        Self {
            epoch_and_active: CachePadded(AtomicU64::new(0)),
            remaining: CachePadded(AtomicUsize::new(0)),
            sleeping: CachePadded(AtomicUsize::new(0)),
            job_fn: AtomicPtr::new(std::ptr::null_mut()),
            job_ctx: AtomicPtr::new(std::ptr::null_mut()),
            shutdown: AtomicBool::new(false),
            in_use: AtomicBool::new(false),
            sleep_mu: Mutex::new(()),
            sleep_cv: Condvar::new(),
            done_mu: Mutex::new(()),
            done_cv: Condvar::new(),
            caller_sleeping: AtomicBool::new(false),
            panic_slot: Mutex::new(None),
        }
    }

    #[cold]
    #[inline(never)]
    fn record_panic(&self, payload: Box<dyn Any + Send + 'static>) {
        let mut slot = self.panic_slot.lock();
        if slot.is_none() {
            *slot = Some(payload);
        }
    }
}

/// Low-latency persistent worker pool tailored for short, frequent search barriers.
///
/// The calling thread participates as worker `0`, while `num_threads - 1` persistent OS
/// threads spin briefly between waves before parking on a condvar at 0% CPU.
/// Re-entrant nested calls automatically fall back to sequential execution on the caller.
pub struct SpinPool {
    num_threads: usize,
    shared: Arc<SharedDispatch>,
    handles: Vec<JoinHandle<()>>,
}

impl std::fmt::Debug for SpinPool {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("SpinPool")
            .field("num_threads", &self.num_threads)
            .finish()
    }
}

impl SpinPool {
    pub fn new(num_threads: usize) -> Self {
        let num_threads = num_threads.max(1);
        let shared = Arc::new(SharedDispatch::new());
        let mut handles = Vec::with_capacity(num_threads.saturating_sub(1));
        for worker_idx in 1..num_threads {
            let s = Arc::clone(&shared);
            let handle = thread::Builder::new()
                .name(format!("sts2-spin-{worker_idx}"))
                .spawn(move || worker_loop(worker_idx, s))
                .expect("failed to spawn SpinPool worker thread");
            handles.push(handle);
        }
        Self {
            num_threads,
            shared,
            handles,
        }
    }

    #[inline(always)]
    pub fn num_threads(&self) -> usize {
        self.num_threads
    }

    /// Executes `f(worker_idx)` for `worker_idx` in `0..active_workers` in parallel.
    #[inline]
    pub fn dispatch_indexed<F>(&self, active_workers: usize, f: F)
    where
        F: Fn(usize) + Sync,
    {
        let active = active_workers.min(self.num_threads);
        if active <= 1 {
            if active == 1 {
                f(0);
            }
            return;
        }
        if self
            .shared
            .in_use
            .compare_exchange(false, true, Ordering::Acquire, Ordering::Relaxed)
            .is_err()
        {
            for w in 0..active {
                f(w);
            }
            return;
        }

        fn trampoline<F: Fn(usize) + Sync>(ctx: *const (), worker_idx: usize) {
            // SAFETY: `ctx` points to the live stack-allocated `F` on the caller until
            // `remaining` reaches 0 and all workers have exited `trampoline`.
            let func = unsafe { &*(ctx as *const F) };
            func(worker_idx);
        }

        let s = &self.shared;
        s.job_fn.store(trampoline::<F> as *mut (), Ordering::Relaxed);
        s.job_ctx
            .store((&f as *const F).cast_mut().cast::<()>(), Ordering::Relaxed);
        s.remaining.0.store(active - 1, Ordering::Relaxed);

        let prev_ep = s.epoch_and_active.0.load(Ordering::Relaxed) >> 16;
        let next_ep = prev_ep.wrapping_add(1) & 0x0000_FFFF_FFFF_FFFF;
        let packed = (next_ep << 16) | ((active as u64) & 0xFFFF);
        s.epoch_and_active.0.store(packed, Ordering::SeqCst);
        if s.sleeping.0.load(Ordering::SeqCst) > 0 {
            let _guard = s.sleep_mu.lock();
            s.sleep_cv.notify_all();
        }

        let caller_res = catch_unwind(AssertUnwindSafe(|| f(0)));

        let mut spins = 0u32;
        while s.remaining.0.load(Ordering::Acquire) != 0 {
            if spins < CALLER_WAIT_SPIN_ITERS {
                std::hint::spin_loop();
                spins += 1;
            } else {
                let mut guard = s.done_mu.lock();
                s.caller_sleeping.store(true, Ordering::SeqCst);
                if s.remaining.0.load(Ordering::SeqCst) != 0 {
                    s.done_cv.wait(&mut guard);
                }
                s.caller_sleeping.store(false, Ordering::Relaxed);
                spins = 0;
            }
        }

        s.job_fn.store(std::ptr::null_mut(), Ordering::Relaxed);
        s.job_ctx.store(std::ptr::null_mut(), Ordering::Relaxed);
        let worker_panic = s.panic_slot.lock().take();
        s.in_use.store(false, Ordering::Release);

        if let Err(payload) = caller_res {
            resume_unwind(payload);
        }
        if let Some(payload) = worker_panic {
            resume_unwind(payload);
        }
    }

    /// Executes `f(worker_idx, &mut items[worker_idx])` in parallel for each element in `items`.
    /// Requires `items.len() <= self.num_threads()` (extra elements run sequentially if nested).
    #[inline]
    pub fn for_each_worker_mut<T: Send, F>(&self, items: &mut [T], f: F)
    where
        F: Fn(usize, &mut T) + Sync,
    {
        let len = items.len();
        if len == 0 {
            return;
        }
        if len == 1 || self.num_threads <= 1 {
            for (idx, item) in items.iter_mut().enumerate() {
                f(idx, item);
            }
            return;
        }
        if len <= self.num_threads {
            let base = items.as_mut_ptr() as usize;
            let func = &f;
            self.dispatch_indexed(len, move |w_idx| {
                // SAFETY: Each `w_idx` in `0..len` is dispatched to a unique thread and
                // accesses a disjoint element `items[w_idx]`.
                let item = unsafe { &mut *(base as *mut T).add(w_idx) };
                func(w_idx, item);
            });
        } else {
            let next = AtomicUsize::new(0);
            let base = items.as_mut_ptr() as usize;
            let func = &f;
            self.dispatch_indexed(self.num_threads, move |_w_idx| loop {
                let idx = next.fetch_add(1, Ordering::Relaxed);
                if idx >= len {
                    break;
                }
                // SAFETY: `next.fetch_add(1)` hands out unique indices `0..len`.
                let item = unsafe { &mut *(base as *mut T).add(idx) };
                func(idx, item);
            });
        }
    }
}

impl Drop for SpinPool {
    fn drop(&mut self) {
        self.shared.shutdown.store(true, Ordering::SeqCst);
        {
            let _guard = self.shared.sleep_mu.lock();
            self.shared.sleep_cv.notify_all();
        }
        for h in self.handles.drain(..) {
            let _ = h.join();
        }
    }
}

fn worker_loop(worker_idx: usize, shared: Arc<SharedDispatch>) {
    let mut local_epoch = 0u64;
    loop {
        let mut spins = 0u32;
        let packed = loop {
            let cur = shared.epoch_and_active.0.load(Ordering::Acquire);
            if (cur >> 16) != local_epoch {
                break cur;
            }
            if shared.shutdown.load(Ordering::Relaxed) {
                return;
            }
            if spins < SPIN_ITERS_BEFORE_PARK {
                std::hint::spin_loop();
                spins += 1;
            } else {
                let mut guard = shared.sleep_mu.lock();
                shared.sleeping.0.fetch_add(1, Ordering::SeqCst);
                let cur2 = shared.epoch_and_active.0.load(Ordering::SeqCst);
                if (cur2 >> 16) == local_epoch && !shared.shutdown.load(Ordering::SeqCst) {
                    shared.sleep_cv.wait(&mut guard);
                }
                shared.sleeping.0.fetch_sub(1, Ordering::Relaxed);
                drop(guard);
                spins = 0;
            }
        };
        local_epoch = packed >> 16;

        let active = (packed & 0xFFFF) as usize;
        if worker_idx < active {
            let fn_ptr = shared.job_fn.load(Ordering::Relaxed);
            let ctx_ptr = shared.job_ctx.load(Ordering::Relaxed);
            // SAFETY: `job_fn` was cast from `fn(*const (), usize)` before `epoch_and_active` release.
            let trampoline: fn(*const (), usize) = unsafe { std::mem::transmute(fn_ptr) };
            let res = catch_unwind(AssertUnwindSafe(|| trampoline(ctx_ptr, worker_idx)));
            if let Err(payload) = res {
                shared.record_panic(payload);
            }
            if shared.remaining.0.fetch_sub(1, Ordering::SeqCst) == 1
                && shared.caller_sleeping.load(Ordering::SeqCst)
            {
                let _guard = shared.done_mu.lock();
                shared.done_cv.notify_one();
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicI64;

    #[test]
    fn spin_pool_dispatches_all_workers_and_handles_reentrancy() {
        let pool = SpinPool::new(4);
        let sum = AtomicI64::new(0);
        for _ in 0..32 {
            pool.dispatch_indexed(4, |w| {
                // Re-entrant nested dispatch must fall back sequentially without deadlocking.
                pool.dispatch_indexed(4, |inner| {
                    sum.fetch_add((w * 10 + inner) as i64, Ordering::Relaxed);
                });
            });
        }
        let expected_round: i64 = (0..4)
            .flat_map(|w| (0..4).map(move |i| (w * 10 + i) as i64))
            .sum();
        assert_eq!(sum.load(Ordering::Relaxed), expected_round * 32);
    }

    #[test]
    fn spin_pool_for_each_worker_mut_and_idle_wakeup() {
        let pool = SpinPool::new(4);
        let mut data = vec![1usize, 2, 3, 4];
        pool.for_each_worker_mut(&mut data, |w, v| {
            *v += (w + 1) * 100;
        });
        assert_eq!(data, vec![101, 202, 303, 404]);

        std::thread::sleep(std::time::Duration::from_millis(25));
        let mut more = vec![0usize; 10];
        pool.for_each_worker_mut(&mut more, |i, v| {
            *v = i * i;
        });
        assert_eq!(more, vec![0, 1, 4, 9, 16, 25, 36, 49, 64, 81]);
    }

    #[test]
    fn spin_pool_propagates_worker_panic_without_deadlock() {
        let pool = SpinPool::new(4);
        let res = catch_unwind(AssertUnwindSafe(|| {
            pool.dispatch_indexed(4, |w| {
                if w == 2 {
                    panic!("deliberate worker panic");
                }
            });
        }));
        assert!(res.is_err());
        // Pool remains usable after panic recovery.
        let mut out = vec![0usize; 4];
        pool.for_each_worker_mut(&mut out, |w, v| *v = w + 1);
        assert_eq!(out, vec![1, 2, 3, 4]);
    }
}
