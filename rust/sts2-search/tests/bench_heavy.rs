use smallvec::SmallVec;
use std::sync::Arc;
use std::time::Instant;
use sts2_content::Sts2Content;
use sts2_kernel::{
    BattleState, CardHandle, CardInst, CardTempFlags, CombatEngine, ContentDispatcher,
    CreatureHandle, CreatureInst, MonsterInst, PlayerCounters, PlayerInst, RelicInst,
    RootStaticContext, SemanticHistory,
};
use sts2_search::{SearchEngine, SearchPolicy};
use sts2_types::{
    CardId, CardKeywords, CharacterId, CombatSide, GameMode, MonsterId, PileType, PlayerRngSet,
    PlayerTurnPhase, PotionId, RelicId, Rng, RoomType, RunRngSet,
};

fn build_heavy_combat(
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
            encounter_id: format!("HEAVY_{seed}"),
            encounter_is_weak: false,
            room_type,
            encounter_slots,
            game_mode: GameMode::Standard,
            ascension: 0,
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
            total_floor: 40,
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

#[test]
#[ignore = "Heavy 15s+ stress benchmark; run explicitly with --ignored --nocapture"]
fn heavy_silent_choice_combo_boss_15s_plus() {
    let deck = [
        (CardId::Acrobatics, 0),
        (CardId::Acrobatics, 0),
        (CardId::Prepared, 1),
        (CardId::Prepared, 0),
        (CardId::Backflip, 0),
        (CardId::Backflip, 0),
        (CardId::BladeDance, 0),
        (CardId::BladeDance, 0),
        (CardId::CloakAndDagger, 0),
        (CardId::Adrenaline, 0),
        (CardId::Survivor, 0),
        (CardId::Neutralize, 0),
        (CardId::NoxiousFumes, 0),
        (CardId::Footwork, 0),
        (CardId::WellLaidPlans, 0),
        (CardId::DeadlyPoison, 0),
        (CardId::DeadlyPoison, 0),
        (CardId::Finisher, 0),
        (CardId::Reflex, 0),
        (CardId::Tactician, 0),
        (CardId::Burst, 0),
        (CardId::Blur, 0),
        (CardId::StrikeSilent, 0),
        (CardId::StrikeSilent, 0),
        (CardId::StrikeSilent, 0),
        (CardId::DefendSilent, 0),
        (CardId::DefendSilent, 0),
        (CardId::DefendSilent, 0),
    ];
    let root = build_heavy_combat(
        "SILENT_BOSS_COMBO_V1",
        CharacterId::Silent,
        RoomType::Boss,
        2,
        &deck,
        &[
            RelicId::RingOfTheSnake,
            RelicId::Shuriken,
            RelicId::Kunai,
            RelicId::OrnamentalFan,
            RelicId::ToughBandages,
            RelicId::BagOfPreparation,
        ],
        [
            Some(PotionId::BlockPotion),
            Some(PotionId::FirePotion),
            Some(PotionId::EnergyPotion),
        ],
        &[
            (MonsterId::TorchHeadAmalgam, 480, "amalgam"),
            (MonsterId::Queen, 1200, "queen"),
        ],
    );

    let content = Sts2Content;
    let policy = SearchPolicy {
        beam_width: 768,
        max_nodes: 4_000_000,
        time_budget_ms: 0,
        allow_potions: true,
        allow_random_cards: false,
        stop_at_acceptable_battle_hp_loss: false,
        use_beam_width_portfolio: true,
        max_degree_of_parallelism: 8,
        max_card_branches_per_node: 72,
        max_pile_choice_branches_per_action: 42,
        max_hand_choice_branches_per_action: 54,
        ..Default::default()
    };
    let t0 = Instant::now();
    let resp = SearchEngine.solve_state(&root, &policy, &content).unwrap();
    let dt_ms = t0.elapsed().as_secs_f64() * 1000.0;
    println!(
        "[HEAVY_SILENT DOP=8] won={} hp_lost={} pot={} score={} expanded={} transitions={} wall_ms={:.1} trans/sec={:.0} nodes/sec={:.0} avg_packed={} term={}",
        resp.stats.won,
        resp.stats.hp_lost,
        resp.stats.potion_count,
        resp.score,
        resp.nodes_expanded,
        resp.stats.transition_count,
        dt_ms,
        resp.stats.transition_count as f64 / (dt_ms / 1000.0).max(1e-6),
        resp.nodes_expanded as f64 / (dt_ms / 1000.0).max(1e-6),
        resp.stats.avg_packed_state_bytes,
        resp.stats.termination,
    );
    assert!(resp.nodes_expanded > 0);
}

#[test]
#[ignore = "Heavy 15s+ stress benchmark; run explicitly with --ignored --nocapture"]
fn heavy_defect_orb_choice_boss_15s_plus() {
    let deck = [
        (CardId::Darkness, 0),
        (CardId::Hologram, 1),
        (CardId::Hologram, 0),
        (CardId::EchoForm, 0),
        (CardId::BiasedCognition, 0),
        (CardId::Defragment, 0),
        (CardId::Defragment, 0),
        (CardId::Capacitor, 0),
        (CardId::Glacier, 0),
        (CardId::Glacier, 0),
        (CardId::Coolheaded, 1),
        (CardId::Coolheaded, 0),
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
        (CardId::StrikeDefect, 0),
        (CardId::DefendDefect, 0),
        (CardId::DefendDefect, 0),
    ];
    let root = build_heavy_combat(
        "DEFECT_ORB_BOSS_V1",
        CharacterId::Defect,
        RoomType::Boss,
        2,
        &deck,
        &[
            RelicId::CrackedCore,
            RelicId::GoldPlatedCables,
            RelicId::DataDisk,
            RelicId::Lantern,
            RelicId::Anchor,
            RelicId::BagOfPreparation,
        ],
        [
            Some(PotionId::FocusPotion),
            Some(PotionId::BlockPotion),
            Some(PotionId::EnergyPotion),
        ],
        &[
            (MonsterId::TorchHeadAmalgam, 480, "amalgam"),
            (MonsterId::Queen, 1200, "queen"),
        ],
    );

    let content = Sts2Content;
    let policy = SearchPolicy {
        beam_width: 1024,
        max_nodes: 5_000_000,
        time_budget_ms: 0,
        allow_potions: true,
        allow_random_cards: false,
        stop_at_acceptable_battle_hp_loss: false,
        use_beam_width_portfolio: true,
        max_degree_of_parallelism: 8,
        max_card_branches_per_node: 72,
        max_pile_choice_branches_per_action: 42,
        max_hand_choice_branches_per_action: 54,
        ..Default::default()
    };
    let t0 = Instant::now();
    let resp = SearchEngine.solve_state(&root, &policy, &content).unwrap();
    let dt_ms = t0.elapsed().as_secs_f64() * 1000.0;
    println!(
        "[HEAVY_DEFECT DOP=8] won={} hp_lost={} pot={} score={} expanded={} transitions={} wall_ms={:.1} trans/sec={:.0} nodes/sec={:.0} avg_packed={} term={}",
        resp.stats.won,
        resp.stats.hp_lost,
        resp.stats.potion_count,
        resp.score,
        resp.nodes_expanded,
        resp.stats.transition_count,
        dt_ms,
        resp.stats.transition_count as f64 / (dt_ms / 1000.0).max(1e-6),
        resp.nodes_expanded as f64 / (dt_ms / 1000.0).max(1e-6),
        resp.stats.avg_packed_state_bytes,
        resp.stats.termination,
    );
    assert!(resp.nodes_expanded > 0);
}
