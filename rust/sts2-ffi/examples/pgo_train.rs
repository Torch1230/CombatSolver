use smallvec::SmallVec;
use std::ffi::{c_char, c_void, CString};
use std::sync::Arc;
use std::time::Instant;
use sts2_content::Sts2Content;
use sts2_kernel::snapshot::export_live_state;
use sts2_kernel::{
    BattleState, CardHandle, CardInst, CardTempFlags, CombatEngine, ContentDispatcher,
    CreatureHandle, CreatureInst, MonsterInst, PlayerCounters, PlayerInst, RelicInst,
    RootStaticContext, SemanticHistory,
};
use sts2_combat_rs::SolveInCombatJsonResponse;
use sts2_search::{InCombatSolveRequest, SearchPolicy};
use sts2_types::{
    CardId, CardKeywords, CharacterId, CombatSide, GameMode, MonsterId, PileType, PlayerRngSet,
    PlayerTurnPhase, PotionId, RelicId, Rng, RoomType, RunRngSet,
};

type SolveFn = unsafe extern "C" fn(*const u8, usize, *mut *mut u8, *mut usize) -> i32;
type FreeFn = unsafe extern "C" fn(*mut u8, usize);

#[cfg(unix)]
mod dynlib {
    use super::{c_char, c_void, CString};

    const RTLD_NOW: i32 = 2;
    const RTLD_LOCAL: i32 = 0;

    unsafe extern "C" {
        fn dlopen(filename: *const c_char, flags: i32) -> *mut c_void;
        fn dlsym(handle: *mut c_void, symbol: *const c_char) -> *mut c_void;
        fn dlclose(handle: *mut c_void) -> i32;
        fn dlerror() -> *const c_char;
    }

    pub struct NativeLib(*mut c_void);

    impl NativeLib {
        pub fn open(path: &str) -> Self {
            let cpath = CString::new(path).expect("valid library path");
            let handle = unsafe { dlopen(cpath.as_ptr(), RTLD_NOW | RTLD_LOCAL) };
            if handle.is_null() {
                let err = unsafe {
                    let p = dlerror();
                    if p.is_null() {
                        "unknown dlopen error".to_owned()
                    } else {
                        std::ffi::CStr::from_ptr(p).to_string_lossy().into_owned()
                    }
                };
                panic!("dlopen({path}) failed: {err}");
            }
            Self(handle)
        }

        pub unsafe fn symbol<T>(&self, name: &str) -> T {
            let cname = CString::new(name).expect("valid symbol");
            let ptr = unsafe { dlsym(self.0, cname.as_ptr()) };
            assert!(!ptr.is_null(), "dlsym({name}) returned null");
            unsafe { std::mem::transmute_copy(&ptr) }
        }
    }

    impl Drop for NativeLib {
        fn drop(&mut self) {
            unsafe {
                let _ = dlclose(self.0);
            }
        }
    }
}

#[cfg(windows)]
mod dynlib {
    use super::{c_char, c_void, CString};

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn LoadLibraryA(lp_lib_file_name: *const c_char) -> *mut c_void;
        fn GetProcAddress(h_module: *mut c_void, lp_proc_name: *const c_char) -> *mut c_void;
        fn FreeLibrary(h_lib_module: *mut c_void) -> i32;
        fn GetLastError() -> u32;
    }

    pub struct NativeLib(*mut c_void);

    impl NativeLib {
        pub fn open(path: &str) -> Self {
            let cpath = CString::new(path).expect("valid library path");
            let handle = unsafe { LoadLibraryA(cpath.as_ptr()) };
            if handle.is_null() {
                let err = unsafe { GetLastError() };
                panic!("LoadLibraryA({path}) failed with Win32 error {err}");
            }
            Self(handle)
        }

        pub unsafe fn symbol<T>(&self, name: &str) -> T {
            let cname = CString::new(name).expect("valid symbol");
            let ptr = unsafe { GetProcAddress(self.0, cname.as_ptr()) };
            assert!(!ptr.is_null(), "GetProcAddress({name}) returned null");
            unsafe { std::mem::transmute_copy(&ptr) }
        }
    }

    impl Drop for NativeLib {
        fn drop(&mut self) {
            unsafe {
                let _ = FreeLibrary(self.0);
            }
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn build_combat(
    seed: &str,
    character: CharacterId,
    room_type: RoomType,
    act_index: i32,
    deck_specs: &[(CardId, i32)],
    relics: &[RelicId],
    potions: [Option<PotionId>; 3],
    enemies: &[(MonsterId, i32, &str)],
) -> BattleState {
    let content = Sts2Content;
    let run_rngs = RunRngSet::from_string_seed(seed);
    let player_rngs = PlayerRngSet::from_seed(run_rngs.seed);
    let pc_handle = CreatureHandle(1);

    let mut cards = Vec::with_capacity(deck_specs.len());
    let mut deck_handles = Vec::with_capacity(deck_specs.len());
    for (idx, &(cid, upg)) in deck_specs.iter().enumerate() {
        let meta = content.card_meta(cid).unwrap();
        let h = CardHandle((idx + 1) as u32);
        deck_handles.push(h);
        cards.push(CardInst {
            handle: h,
            id: cid,
            upgrade_level: upg,
            canonical_base_energy_cost: meta.canonical_energy_cost as i16,
            base_energy_cost: meta.canonical_energy_cost as i16,
            captured_energy_x_value: 0,
            base_replay_count: 0,
            floor_added_to_deck: sts2_kernel::OptI16::some(1),
            deck_card_handle: sts2_kernel::OptCardHandle::some(h),
            clone_of_handle: sts2_kernel::OptCardHandle::NONE,
            temp_star_cost_override_this_turn: sts2_kernel::OptI16::NONE,
            temp_cost_override_this_turn: sts2_kernel::OptI16::NONE,
            temp_cost_override_this_turn_or_until_played: sts2_kernel::OptI16::NONE,
            temp_cost_override_this_combat: sts2_kernel::OptI16::NONE,
            local_keywords: meta.base_keywords,
            keywords_added_from_outside: CardKeywords::empty(),
            keywords_removed_from_outside: CardKeywords::empty(),
            temp_flags: CardTempFlags::empty(),
            affliction: None,
            ext_index: None,
            pile: PileType::Deck,
            removed_from_state: false,
            transform_into_after_play: None,
        });
    }

    let mut creatures = vec![CreatureInst {
        handle: pc_handle,
        combat_id: Some(0),
        side: CombatSide::Player,
        slot_name: None,
        is_player: true,
        pet_owner_player_index: None,
        monster_id: None,
        current_hp: character.starting_hp(),
        max_hp: character.starting_hp(),
        block: 0,
        cumulative_hp_lost: 0,
        is_detached: false,
        monster: None,
        has_minion_power: false,
        powers: Vec::new(),
    }];
    let mut enemy_handles = Vec::new();
    let mut encounter_slots = Vec::new();
    for (idx, &(mid, hp, slot)) in enemies.iter().enumerate() {
        let eh = CreatureHandle((idx + 2) as u32);
        enemy_handles.push(eh);
        encounter_slots.push(slot.to_owned());
        creatures.push(CreatureInst {
            handle: eh,
            combat_id: Some((idx + 1) as u32),
            side: CombatSide::Enemy,
            slot_name: Some(std::borrow::Cow::Owned(slot.to_owned())),
            is_player: false,
            pet_owner_player_index: None,
            monster_id: Some(mid),
            current_hp: hp,
            max_hp: hp,
            block: 0,
            cumulative_hp_lost: 0,
            is_detached: false,
            monster: Some(Box::new(MonsterInst {
                monster_id: mid,
                rng: Rng::from_seed(run_rngs.seed + 1 + idx as u64),
                is_performing_move: false,
                spawned_this_turn: false,
                current_state_id: std::borrow::Cow::Borrowed(""),
                next_move_id: None,
                next_move_can_transition_away: true,
                performed_first_move: false,
                state_log_ids: Vec::new(),
                transient_move_follow_up_state_id: None,
                setup_fields: Default::default(),
                private_fields: Default::default(),
            })),
            has_minion_power: false,
            powers: Vec::new(),
        });
    }

    let mut state = BattleState {
        static_ctx: Arc::new(RootStaticContext {
            encounter_id: format!("PGO_{seed}"),
            encounter_is_weak: false,
            room_type,
            encounter_slots,
            game_mode: GameMode::Standard,
            ascension: 10,
            character_id: character,
            dominion_id: None,
            run_model_ids: Vec::new(),
            card_generation_pools: Vec::new(),
            colorless_card_pool: Vec::new(),
            curse_card_pool: Vec::new(),
            other_character_card_pool: Vec::new(),
            tarot_card_pool: Vec::new(),
            potion_generation_pool: Vec::new(),
            transformation_pools: Vec::new(),
            map_col: 0,
            map_row: 0,
            act_index,
            total_floor: 30,
            ..Default::default()
        }),
        current_side: CombatSide::Player,
        round_number: 1,
        is_in_progress: false,
        is_starting: false,
        won: false,
        is_player_extra_turn: false,
        gold_was_stolen: false,
        battleworn_dummy_timed_out: false,
        end_player_turn_requested: false,
        card_action_boundary_depth: 0,
        next_creature_id: (enemies.len() + 1) as u32,
        initial_encounter_monster_count: enemies.len(),
        next_card_handle: (cards.len() + 1) as u32,
        next_creature_handle: (enemies.len() + 2) as u32,
        next_power_handle: 1,
        next_attack_id: 1,
        run_rngs,
        player_rngs,
        player: PlayerInst {
            creature_handle: pc_handle,
            current_hp: character.starting_hp(),
            max_hp: character.starting_hp(),
            block: 0,
            cumulative_hp_lost: 0,
            gold: 250,
            max_energy: 3,
            base_orb_slot_count: character.base_orb_slot_count(),
            is_active_for_hooks: true,
            can_use_or_remove_potions: true,
            energy: 0,
            stars: 0,
            phase: PlayerTurnPhase::None,
            turn_number: 1,
            counters: PlayerCounters::default(),
            hand: Vec::new(),
            draw: Vec::new(),
            discard: Vec::new(),
            exhaust: Vec::new(),
            play: Vec::new(),
            deck: deck_handles,
            potion_slots: smallvec::smallvec![potions[0], potions[1], potions[2]],
            combat_generated_potion_mask: 0,
            orb_capacity: character.base_orb_slot_count(),
            orbs: Vec::new(),
            arrows: Vec::new(),
            relics: relics
                .iter()
                .map(|&id| RelicInst {
                    id,
                    is_wax: false,
                    is_melted: false,
                    stack_count: 1,
                    floor_added_to_deck: None,
                    private_fields: Default::default(),
                })
                .collect(),
            card_or_potion_effect_depth: 0,
            death_save_use_count: 0,
            death_save_relic_hp_restored: 0,
            death_save_potion_hp_restored: 0,
        },
        cards,
        card_extensions: Vec::new(),
        creatures,
        power_extensions: Vec::new(),
        ally_handles: vec![pc_handle],
        enemy_handles: enemy_handles.clone(),
        escaped_handles: SmallVec::new(),
        removed_handles: SmallVec::new(),
        spawned_enemy_handles: SmallVec::from_slice(&enemy_handles),
        pet_handles: SmallVec::new(),
        attacking_creatures: SmallVec::new(),
        deferred_death_cleanup: SmallVec::new(),
        damage_history: Vec::new(),
        semantic_history: SemanticHistory::default(),
        pending: None,
        vakuu_auto_select_depth: 0,
        hook_cache: Default::default(),
        deck_dirty: Default::default(),
        relic_dirty_mask: Default::default(),
        handle_layout: Default::default(),
        card_meta_dirty: Default::default(),
        extra_clutter_hint: Default::default(),
        eot_card_cleanup_dirty: Default::default(),
    };

    CombatEngine::start_combat(&mut state, &content).unwrap();
    state
}

fn run_case(
    solve_fn: SolveFn,
    free_fn: FreeFn,
    label: &str,
    state: &BattleState,
    beam_width: usize,
    max_nodes: usize,
    dop: usize,
) {
    let policy = SearchPolicy {
        beam_width,
        max_nodes,
        time_budget_ms: 0,
        allow_potions: true,
        allow_random_cards: false,
        stop_at_acceptable_battle_hp_loss: false,
        use_beam_width_portfolio: true,
        max_degree_of_parallelism: dop,
        max_card_branches_per_node: 64,
        max_pile_choice_branches_per_action: 36,
        max_hand_choice_branches_per_action: 48,
        ..Default::default()
    };
    let req = InCombatSolveRequest {
        policy,
        root_state_json: Some(export_live_state(state).expect("export live state")),
        trace_tag: Some(label.to_owned()),
    };
    let req_bytes = serde_json::to_vec(&req).expect("serialize request");
    let mut out_ptr: *mut u8 = std::ptr::null_mut();
    let mut out_len: usize = 0;

    let t0 = Instant::now();
    let rc = unsafe { solve_fn(req_bytes.as_ptr(), req_bytes.len(), &mut out_ptr, &mut out_len) };
    let dt_ms = t0.elapsed().as_secs_f64() * 1000.0;
    assert_eq!(rc, 0, "sts2_rs_solve_in_combat failed on {label} (rc={rc})");
    assert!(!out_ptr.is_null() && out_len > 0, "empty response on {label}");

    let resp_bytes = unsafe { std::slice::from_raw_parts(out_ptr, out_len) };
    let resp: SolveInCombatJsonResponse =
        serde_json::from_slice(resp_bytes).expect("parse response");
    unsafe { free_fn(out_ptr, out_len) };

    assert!(
        resp.error.is_none() && resp.outcome == "Ok",
        "solve error on {label}: outcome={} {:?} ({:?})",
        resp.outcome,
        resp.error_code,
        resp.error
    );
    let sol = resp.solution.expect("missing solution");
    println!(
        "[PGO-TRAIN {label:22}] won={:<5} hp_lost={:3} nodes={:7} trans={:8} wall_ms={:7.1}",
        sol.stats.won,
        sol.stats.hp_lost,
        sol.nodes_expanded,
        sol.stats.transition_count,
        dt_ms,
    );
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let lib_path = args
        .get(1)
        .expect("usage: pgo_train <path-to-instrumented-sts2_combat_rs-lib> [dop]");
    let dop: usize = args.get(2).and_then(|s| s.parse().ok()).unwrap_or(4);

    let lib = dynlib::NativeLib::open(lib_path);
    let solve_fn: SolveFn = unsafe { lib.symbol("sts2_rs_solve_in_combat") };
    let free_fn: FreeFn = unsafe { lib.symbol("sts2_rs_free_buffer") };

    // 1. Ironclad multi-enemy elite (exhaust/choice/growth/potions)
    let ironclad = build_combat(
        "IC_ELITE_V1",
        CharacterId::Ironclad,
        RoomType::Elite,
        1,
        &[
            (CardId::Bash, 1),
            (CardId::ShrugItOff, 1),
            (CardId::ShrugItOff, 0),
            (CardId::PommelStrike, 1),
            (CardId::Headbutt, 0),
            (CardId::TrueGrit, 1),
            (CardId::BurningPact, 0),
            (CardId::Feed, 0),
            (CardId::Inflame, 1),
            (CardId::Shockwave, 0),
            (CardId::TwinStrike, 0),
            (CardId::Stomp, 0),
            (CardId::BodySlam, 1),
            (CardId::StrikeIronclad, 0),
            (CardId::StrikeIronclad, 0),
            (CardId::StrikeIronclad, 0),
            (CardId::DefendIronclad, 0),
            (CardId::DefendIronclad, 0),
            (CardId::DefendIronclad, 0),
        ],
        &[
            RelicId::BurningBlood,
            RelicId::Lantern,
            RelicId::BagOfPreparation,
            RelicId::Orichalcum,
        ],
        [
            Some(PotionId::BlockPotion),
            Some(PotionId::FirePotion),
            None,
        ],
        &[
            (MonsterId::Mawler, 180, "mawler"),
            (MonsterId::Axebot, 120, "axebot"),
        ],
    );
    run_case(solve_fn, free_fn, "ironclad_elite_med", &ironclad, 192, 220_000, dop);

    // 2. Silent choice-combo boss (heavy hand choices, shivs, poison, discard)
    let silent = build_combat(
        "SILENT_BOSS_V1",
        CharacterId::Silent,
        RoomType::Boss,
        2,
        &[
            (CardId::Acrobatics, 0),
            (CardId::Acrobatics, 0),
            (CardId::Prepared, 1),
            (CardId::Backflip, 0),
            (CardId::Backflip, 0),
            (CardId::BladeDance, 0),
            (CardId::CloakAndDagger, 0),
            (CardId::Adrenaline, 0),
            (CardId::Survivor, 0),
            (CardId::Neutralize, 0),
            (CardId::NoxiousFumes, 0),
            (CardId::Footwork, 0),
            (CardId::WellLaidPlans, 0),
            (CardId::DeadlyPoison, 0),
            (CardId::Finisher, 0),
            (CardId::Reflex, 0),
            (CardId::Tactician, 0),
            (CardId::Burst, 0),
            (CardId::Blur, 0),
            (CardId::StrikeSilent, 0),
            (CardId::StrikeSilent, 0),
            (CardId::DefendSilent, 0),
            (CardId::DefendSilent, 0),
        ],
        &[
            RelicId::RingOfTheSnake,
            RelicId::Shuriken,
            RelicId::Kunai,
            RelicId::OrnamentalFan,
            RelicId::ToughBandages,
        ],
        [
            Some(PotionId::BlockPotion),
            Some(PotionId::FirePotion),
            Some(PotionId::EnergyPotion),
        ],
        &[
            (MonsterId::TorchHeadAmalgam, 280, "amalgam"),
            (MonsterId::Queen, 480, "queen"),
        ],
    );
    run_case(solve_fn, free_fn, "silent_boss_heavy", &silent, 256, 180_000, dop);

    // 3. Defect orb + hologram boss
    let defect = build_combat(
        "DEFECT_BOSS_V1",
        CharacterId::Defect,
        RoomType::Boss,
        2,
        &[
            (CardId::Darkness, 0),
            (CardId::Hologram, 1),
            (CardId::Hologram, 0),
            (CardId::EchoForm, 0),
            (CardId::BiasedCognition, 0),
            (CardId::Defragment, 0),
            (CardId::Capacitor, 0),
            (CardId::Glacier, 0),
            (CardId::Coolheaded, 1),
            (CardId::BallLightning, 0),
            (CardId::ColdSnap, 0),
            (CardId::CompileDriver, 0),
            (CardId::Skim, 0),
            (CardId::Turbo, 0),
            (CardId::Loop, 0),
            (CardId::Zap, 0),
            (CardId::Dualcast, 0),
            (CardId::Leap, 0),
            (CardId::ChargeBattery, 0),
            (CardId::StrikeDefect, 0),
            (CardId::DefendDefect, 0),
            (CardId::DefendDefect, 0),
        ],
        &[
            RelicId::CrackedCore,
            RelicId::GoldPlatedCables,
            RelicId::DataDisk,
            RelicId::Lantern,
            RelicId::Anchor,
        ],
        [
            Some(PotionId::FocusPotion),
            Some(PotionId::BlockPotion),
            Some(PotionId::EnergyPotion),
        ],
        &[
            (MonsterId::TorchHeadAmalgam, 260, "amalgam"),
            (MonsterId::Queen, 450, "queen"),
        ],
    );
    run_case(solve_fn, free_fn, "defect_boss_heavy", &defect, 256, 300_000, dop);

    // 4. Regent star + forge + draw-pile choice elite
    let regent = build_combat(
        "REGENT_ELITE_V1",
        CharacterId::Regent,
        RoomType::Elite,
        1,
        &[
            (CardId::Venerate, 1),
            (CardId::Glow, 0),
            (CardId::ShiningStrike, 0),
            (CardId::CloakOfStars, 0),
            (CardId::ParticleWall, 0),
            (CardId::LunarBlast, 0),
            (CardId::CrescentSpear, 0),
            (CardId::TheSmith, 0),
            (CardId::BeatIntoShape, 0),
            (CardId::SummonForth, 0),
            (CardId::SeekingEdge, 0),
            (CardId::Tutor, 0),
            (CardId::Charge, 0),
            (CardId::Glimmer, 0),
            (CardId::StrikeRegent, 0),
            (CardId::StrikeRegent, 0),
            (CardId::DefendRegent, 0),
            (CardId::DefendRegent, 0),
        ],
        &[RelicId::Lantern, RelicId::BagOfPreparation, RelicId::Vajra],
        [Some(PotionId::StrengthPotion), Some(PotionId::BlockPotion), None],
        &[
            (MonsterId::Mawler, 170, "mawler"),
            (MonsterId::CorpseSlug, 110, "slug"),
        ],
    );
    run_case(solve_fn, free_fn, "regent_elite_med", &regent, 192, 220_000, dop);

    // 5. Necrobinder summon/osty + discard/draw choice boss
    let necro = build_combat(
        "NECRO_BOSS_V1",
        CharacterId::Necrobinder,
        RoomType::Boss,
        1,
        &[
            (CardId::Bodyguard, 1),
            (CardId::Cleanse, 0),
            (CardId::Graveblast, 0),
            (CardId::SculptingStrike, 0),
            (CardId::Seance, 0),
            (CardId::Snap, 0),
            (CardId::Dredge, 0),
            (CardId::TheScythe, 0),
            (CardId::TimesUp, 0),
            (CardId::Undeath, 0),
            (CardId::Transfigure, 0),
            (CardId::StrikeNecrobinder, 0),
            (CardId::StrikeNecrobinder, 0),
            (CardId::StrikeNecrobinder, 0),
            (CardId::DefendNecrobinder, 0),
            (CardId::DefendNecrobinder, 0),
            (CardId::DefendNecrobinder, 0),
        ],
        &[RelicId::Anchor, RelicId::BagOfPreparation, RelicId::Orichalcum],
        [Some(PotionId::BlockPotion), Some(PotionId::FirePotion), None],
        &[
            (MonsterId::Queen, 320, "queen"),
            (MonsterId::Axebot, 120, "axebot"),
        ],
    );
    run_case(solve_fn, free_fn, "necro_boss_heavy", &necro, 256, 300_000, dop);

    // 6. Fool arrows + melodies + draw-pile choice elite
    let fool = build_combat(
        "FOOL_ELITE_V1",
        CharacterId::Fool,
        RoomType::Elite,
        1,
        &[
            (CardId::Quiver, 1),
            (CardId::Nock, 0),
            (CardId::QuickShot, 1),
            (CardId::HeavyShot, 0),
            (CardId::WhistlingArrows, 0),
            (CardId::TwinShot, 0),
            (CardId::RepeatShot, 0),
            (CardId::KiChant, 0),
            (CardId::ChoLimbs, 0),
            (CardId::WahTouch, 0),
            (CardId::Coda, 0),
            (CardId::LockedIn, 0),
            (CardId::StrikeFool, 0),
            (CardId::StrikeFool, 0),
            (CardId::DefendFool, 0),
            (CardId::DefendFool, 0),
        ],
        &[RelicId::BagOfPreparation, RelicId::Lantern],
        [Some(PotionId::BlockPotion), None, None],
        &[
            (MonsterId::Mawler, 160, "mawler"),
            (MonsterId::CorpseSlug, 100, "slug"),
        ],
    );
    run_case(solve_fn, free_fn, "fool_elite_med", &fool, 192, 220_000, dop);
}
