use crate::ABI_VERSION;
use crate::generated_contract_constants::{
    MAX_SOFT_TIME_BUDGET_MS, SUPPORTED_GAME_MODES, SUPPORTED_GAME_VERSION, SUPPORTED_ROOM_TYPES,
    SUPPORTED_VANILLA_MODIFIERS,
};
use serde::{Deserialize, Serialize};
use smallvec::SmallVec;
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Instant;
use sts2_content::Sts2Content;
use sts2_kernel::snapshot::{LiveStateJson, import_live_state};
use sts2_kernel::{
    BattleState, CardExtension, CardHandle, CardInst, ChoiceRequest, ChoiceTiming, CombatEngine,
    ContentDispatcher, CreatureHandle, KernelErrorKind, StepOutcome,
};
use sts2_search::eval::{
    ActEndingBossPolicy, BossHpStrategy, EvalMode, PotionSlotDirective, PotionUsePolicy,
    PotionValuationRegistry, RelicCounterId, RelicCounterRule, RootEvalBaseline,
    SolverPotionDirective, SolverPotionPolicy, SolverTheftPolicy,
    compute_beam_rank_score_with_centi, compute_terminal_rank_score_with_centi, evaluate_fast,
    evaluate_full,
};
use sts2_search::novelty::{NoveltyPortfolioBudget, NoveltySearchOptions};
use sts2_search::por::try_classify_potion_use_for_pass;
use sts2_search::portfolio::PortfolioSchedulingMode;
use sts2_search::{PlannedAction, SearchEngine, SearchPolicy, SearchProgress};
use sts2_types::{CombatSide, PileType, PlayerTurnPhase, PotionId, PowerId, RunRngType};

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct HostPotionDirectiveDto {
    pub slot: i32,
    pub potion_id: String,
    pub directive: String,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct HostRelicCounterRuleDto {
    pub id: String,
    pub enabled: bool,
    pub minimum: i32,
    pub maximum: i32,
    pub hp_allowance: i32,
    pub priority: i32,
}

#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct HostGrowthBudgetsDto {
    pub hand_of_greed: i32,
    pub the_hunt: i32,
    pub feed: i32,
    pub royalties: i32,
    pub alchemize: i32,
    pub genetic_algorithm: i32,
    pub the_scythe: i32,
    pub goopy: i32,
    pub forbidden_grimoire: i32,
    pub mad_science: i32,
    pub show_off: i32,
    #[serde(default)]
    pub third_party: Option<BTreeMap<String, i32>>,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct HostNoveltySearchDto {
    pub width: i32,
    pub familiar_allowance: i32,
    pub max_open: i32,
    pub max_novelty_entries: i32,
    pub max_actions: i32,
    pub max_turns: i32,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct HostNoveltyBudgetDto {
    pub time_divisor: i32,
    pub maximum_milliseconds: i32,
    pub maximum_expanded_nodes: i32,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct HostPolicyDto {
    pub potion_policy: String,
    #[serde(default)]
    pub potion_directives: Vec<HostPotionDirectiveDto>,
    #[serde(default)]
    pub potion_hp_threshold_overrides: BTreeMap<String, i32>,
    #[serde(default)]
    pub predict_potion_reward: bool,
    #[serde(default = "default_true")]
    pub relic_strategy_enabled: bool,
    #[serde(default)]
    pub relic_counter_rules: Vec<HostRelicCounterRuleDto>,
    #[serde(default)]
    pub growth_budgets: HostGrowthBudgetsDto,
    #[serde(default)]
    pub brightest_flame_max_hp_loss_limit: Option<i32>,
    #[serde(default)]
    pub ignore_long_term_rewards: bool,
    #[serde(default)]
    pub act_transition_boss_hp_strategy: Option<String>,
    #[serde(default)]
    pub final_boss_hp_strategy: Option<String>,
    pub acceptable_battle_hp_loss: i32,
    pub stop_at_acceptable_battle_hp_loss: bool,
    pub use_beam_width_portfolio: bool,
    pub use_novelty_portfolio: bool,
    pub use_early_turn_exploration: bool,
    pub beam_width: i32,
    #[serde(default)]
    pub potion_free_beam_width: Option<i32>,
    #[serde(default)]
    pub potion_beam_width: Option<i32>,
    pub max_expanded_nodes: i32,
    pub max_card_branches_per_node: i32,
    pub max_pile_choice_branches_per_action: i32,
    pub max_hand_choice_branches_per_action: i32,
    pub soft_time_budget_milliseconds: i32,
    #[serde(default)]
    pub theft_policy: Option<String>,
    #[serde(default)]
    pub portfolio_options_version: Option<i32>,
    #[serde(default)]
    pub beam_width_portfolio_widths: Option<Vec<i32>>,
    #[serde(default)]
    pub beam_width_portfolio_plain_baseline_member: Option<bool>,
    #[serde(default)]
    pub reallocated_refinement_portfolio: Option<bool>,
    #[serde(default)]
    pub offensive_refinement_portfolio: Option<bool>,
    #[serde(default)]
    pub bounded_offensive_refinement_portfolio: Option<bool>,
    #[serde(default)]
    pub stop_portfolio_at_hp_target: Option<bool>,
    #[serde(default)]
    pub adaptive_novelty_refinement: Option<bool>,
    #[serde(default)]
    pub novelty_search: Option<HostNoveltySearchDto>,
    #[serde(default)]
    pub novelty_budget: Option<HostNoveltyBudgetDto>,
    #[serde(default)]
    pub early_turn_exploration_depth: Option<i32>,
    #[serde(default)]
    pub early_turn_exploration_budget_milliseconds: Option<i32>,
    #[serde(default)]
    pub portfolio_scheduling_mode: Option<String>,
}

fn default_true() -> bool {
    true
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostSolveRequest {
    pub abi_version: i32,
    pub request_id: String,
    pub live_state: LiveStateJson,
    pub character_id: String,
    pub ascension: u8,
    pub game_mode: String,
    #[serde(default)]
    pub dominion_id: Option<String>,
    #[serde(default)]
    pub run_model_ids: Vec<String>,
    pub encounter_is_weak: bool,
    pub initial_encounter_monster_count: usize,
    pub total_floor: i32,
    pub act_index: i32,
    pub map_col: i32,
    pub map_row: i32,
    pub prior_battle_hp_lost: i32,
    pub search_budget_milliseconds: i32,
    pub overall_timeout_milliseconds: i32,
    pub max_degree_of_parallelism: i32,
    pub policy: serde_json::Value,
    #[serde(default)]
    pub potion_reward_replacement_hp_credit: Option<i32>,
    #[serde(default)]
    pub is_non_final_act3_boss: Option<bool>,
    #[serde(default)]
    pub initial_brightest_flame_max_hp_spent: Option<i32>,
    #[serde(default)]
    pub has_murderous_modifier: bool,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostChoiceCardTokenDto {
    pub card_id: String,
    pub upgrade_level: i32,
    pub option_occurrence: i32,
    pub source_occurrence: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub state_key: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostChoiceTraceDto {
    pub timing: String,
    pub source_id: String,
    pub source_pile: String,
    pub cards: Vec<HostChoiceCardTokenDto>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostActionTraceDto {
    pub turn: i32,
    pub kind: String,
    pub card_id: String,
    pub card_occurrence: i32,
    pub card_upgrade_level: i32,
    pub card_enchantment_id: String,
    pub target_index: i32,
    pub target_combat_id: Option<u32>,
    pub potion_id: String,
    pub potion_slot: i32,
    pub choices: Vec<HostChoiceTraceDto>,
    pub flashed_relic_ids: Vec<String>,
    pub killed_enemy_combat_ids: Vec<u32>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostTurnOutcomeDto {
    pub turn: i32,
    pub hp_lost: i32,
    pub hp_recovered: i32,
    pub enemy_hp_lost: i32,
    pub sold_hp: i32,
    pub max_block: i32,
    pub actual_block: i32,
    pub energy_left: i32,
    pub potion_count: i32,
    pub potion_strategic_cost: i32,
    pub combat_ended: bool,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostTerminalSnapshotDto {
    pub player_dead: bool,
    pub all_enemies_dead: bool,
    pub player_hp: i32,
    pub player_max_hp: i32,
    pub cumulative_player_hp_lost: i32,
    pub recovered_player_hp: i32,
    pub projected_player_hp: i32,
    pub player_block: i32,
    pub enemy_hp: i32,
    pub alive_enemy_count: i32,
    pub energy: i32,
    pub stars: i32,
    pub hand_count: i32,
    pub outstanding_stolen_resource: i32,
    pub turn: i32,
    pub shuffles_crossed: i32,
    pub post_combat_relic_heal: i32,
    pub projected_battle_hp_lost: i32,
    pub combat_ended_turn: Option<i32>,
    pub death_turn: Option<i32>,
    pub only_death_routes: bool,
    pub confidence: String,
    pub search_boundary: String,
    pub has_risk: bool,
    #[serde(default)]
    pub explicit_potion_count: Option<i32>,
    #[serde(default)]
    pub total_potion_count: Option<i32>,
    #[serde(default)]
    pub optional_paid_potion_count: Option<i32>,
    #[serde(default)]
    pub optional_potion_strategic_cost: Option<i32>,
    #[serde(default)]
    pub raw_potion_strategic_cost: Option<i32>,
    #[serde(default)]
    pub used_potion_slot_mask: Option<u16>,
    #[serde(default)]
    pub ambergris_count: Option<i32>,
    #[serde(default)]
    pub net_persistent_hp_delta_centi: Option<i32>,
    #[serde(default)]
    pub net_potion_opportunity_cost_centi: Option<i32>,
    #[serde(default)]
    pub strategic_hp_deficit: Option<i32>,
    #[serde(default)]
    pub optional_potion_whole_hp: Option<i32>,
    #[serde(default)]
    pub score: Option<i64>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostPotionUseDto {
    pub id: String,
    pub turn: Option<i32>,
    pub slot: Option<i32>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostResultDto {
    pub actions: Vec<HostActionTraceDto>,
    pub turn_outcomes: Vec<HostTurnOutcomeDto>,
    pub terminal: HostTerminalSnapshotDto,
    pub potion_uses: Vec<HostPotionUseDto>,
    pub expanded_nodes: i64,
    pub search_elapsed_milliseconds: f64,
    pub expanded_parents: Option<i64>,
    pub transition_count: Option<i64>,
    pub choice_replay_attempts: Option<i64>,
    pub observed_peak_parallelism: Option<i32>,
    pub active_phase_label: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostProgressDto {
    pub expanded_nodes: i64,
    pub max_turn_reached: i32,
    pub elapsed_milliseconds: f64,
    pub current_best_projected_hp_loss: i32,
    pub current_best_won: bool,
    pub current_best_combat_ended_turn: Option<i32>,
    pub current_best_potion_count: i32,
    pub current_best: Option<HostResultDto>,
    pub expanded_parents: Option<i64>,
    pub transition_count: Option<i64>,
    pub choice_replay_attempts: Option<i64>,
    pub observed_peak_parallelism: Option<i32>,
    pub active_phase_label: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostSolveResponse {
    pub abi_version: i32,
    pub outcome: String,
    pub failure_code: Option<String>,
    pub field_path: Option<String>,
    pub error: Option<String>,
    pub result: Option<HostResultDto>,
    pub best_so_far: Option<HostResultDto>,
    pub effective_degree_of_parallelism: i32,
    pub total_elapsed_milliseconds: f64,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostEligibilityHostInputDto {
    pub live_game_version: Option<String>,
    pub is_in_progress: bool,
    pub current_side: String,
    pub is_singleplayer: bool,
    pub player_count: i32,
    pub has_concrete_run_state: bool,
    pub run_player_count: i32,
    pub game_mode: Option<String>,
    #[serde(default)]
    pub modifier_class_names: Vec<String>,
    pub room_type: Option<String>,
    pub player_phase: Option<String>,
    pub test_subject_kills: i32,
    pub wongo_points: i32,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostEligibilityPolicyFlagsDto {
    pub verify_incremental_search: bool,
    pub measure_phase_performance: bool,
    pub include_turn_setup: bool,
    pub transposition_pruning_disabled_mask: u64,
    pub show_off_growth_budget: i32,
    pub has_nonzero_third_party_growth: bool,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostEligibilityRequestDto {
    pub abi_version: i32,
    #[serde(default)]
    pub host: Option<HostEligibilityHostInputDto>,
    #[serde(default)]
    pub policy_flags: Option<HostEligibilityPolicyFlagsDto>,
    #[serde(default)]
    pub policy: Option<serde_json::Value>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostEligibilityResponseDto {
    pub abi_version: i32,
    pub eligible: bool,
    pub failure_code: Option<String>,
    pub field_path: Option<String>,
    pub detail: Option<String>,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostEndTurnChoiceDto {
    pub timing: String,
    #[serde(default)]
    pub source_id: String,
    #[serde(default)]
    pub effect: String,
    #[serde(default)]
    pub source_pile: String,
    #[serde(default)]
    pub cards: Vec<HostChoiceCardTokenDto>,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostEndTurnRiskRequestDto {
    pub abi_version: i32,
    pub live_state: LiveStateJson,
    pub character_id: String,
    pub ascension: u8,
    pub game_mode: String,
    #[serde(default)]
    pub dominion_id: Option<String>,
    #[serde(default)]
    pub run_model_ids: Vec<String>,
    pub encounter_is_weak: bool,
    pub initial_encounter_monster_count: usize,
    pub total_floor: i32,
    pub act_index: i32,
    pub map_col: i32,
    pub map_row: i32,
    #[serde(default)]
    pub has_murderous_modifier: bool,
    #[serde(default)]
    pub turn_start_choices: Vec<HostEndTurnChoiceDto>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostEndTurnRiskResponseDto {
    pub abi_version: i32,
    pub outcome: String,
    pub failure_code: Option<String>,
    pub error: Option<String>,
    pub hp_before: i32,
    pub hp_after: i32,
    pub hp_lost: i32,
    pub player_dead: bool,
    pub monster_moves: Option<String>,
}

fn failed_with_code_resp(
    failure_code: Option<&str>,
    field_path: Option<&str>,
    msg: impl Into<String>,
    dop: i32,
    elapsed_ms: f64,
) -> HostSolveResponse {
    HostSolveResponse {
        abi_version: ABI_VERSION as i32,
        outcome: "Failed".to_owned(),
        failure_code: failure_code.map(str::to_owned),
        field_path: field_path.map(str::to_owned),
        error: Some(msg.into()),
        result: None,
        best_so_far: None,
        effective_degree_of_parallelism: dop.clamp(1, 64),
        total_elapsed_milliseconds: elapsed_ms.max(0.0),
    }
}

fn failed_resp(
    field_path: Option<&str>,
    msg: impl Into<String>,
    dop: i32,
    elapsed_ms: f64,
) -> HostSolveResponse {
    failed_with_code_resp(None, field_path, msg, dop, elapsed_ms)
}

fn timed_out_resp(msg: impl Into<String>, dop: i32, elapsed_ms: f64) -> HostSolveResponse {
    HostSolveResponse {
        abi_version: ABI_VERSION as i32,
        outcome: "TimedOut".to_owned(),
        failure_code: Some("overall_timeout".to_owned()),
        field_path: None,
        error: Some(msg.into()),
        result: None,
        best_so_far: None,
        effective_degree_of_parallelism: dop.clamp(1, 64),
        total_elapsed_milliseconds: elapsed_ms.max(0.0),
    }
}

fn capability_miss_resp(
    failure_code: &str,
    field_path: Option<&str>,
    msg: impl Into<String>,
    dop: i32,
    elapsed_ms: f64,
) -> HostSolveResponse {
    HostSolveResponse {
        abi_version: ABI_VERSION as i32,
        outcome: "CapabilityMiss".to_owned(),
        failure_code: Some(failure_code.to_owned()),
        field_path: field_path.map(str::to_owned),
        error: Some(msg.into()),
        result: None,
        best_so_far: None,
        effective_degree_of_parallelism: dop.clamp(1, 64),
        total_elapsed_milliseconds: elapsed_ms.max(0.0),
    }
}

fn map_unsupported_code(kind: &str) -> &'static str {
    match kind {
        "Encounter" => "encounter_unmapped",
        "Card" | "Relic" | "Power" | "Potion" | "Orb" | "Monster" | "Character"
        | "Enchantment" | "Affliction" | "Dominion" | "RunModel" => "model_unmapped",
        _ => "projection_unsupported",
    }
}

fn parse_boss_hp_strategy(
    val: Option<&str>,
    field: &'static str,
) -> Result<BossHpStrategy, (&'static str, String)> {
    match val {
        None | Some("ProgressionFirst") => Ok(BossHpStrategy::ProgressionFirst),
        Some("MinimizeHpLoss") => Ok(BossHpStrategy::MinimizeHpLoss),
        Some(other) => Err((field, format!("unsupported bossHpStrategy '{other}'"))),
    }
}

struct ValidatedHostPolicyParts {
    potion_policy: SolverPotionPolicy,
    theft_policy: SolverTheftPolicy,
    potion_directives: Vec<PotionSlotDirective>,
    potion_hp_threshold_overrides: BTreeMap<PotionId, i32>,
    relic_counter_rules: Vec<RelicCounterRule>,
    growth_budgets: sts2_kernel::GrowthCounters,
    act_transition_boss_hp_strategy: BossHpStrategy,
    final_boss_hp_strategy: BossHpStrategy,
    beam_width: usize,
    portfolio_scheduling_mode: PortfolioSchedulingMode,
    novelty_options: NoveltySearchOptions,
    novelty_budget: NoveltyPortfolioBudget,
    effective_etc_depth: i32,
}

fn validate_and_parse_host_policy(
    p: &HostPolicyDto,
) -> Result<ValidatedHostPolicyParts, (&'static str, String)> {
    let potion_policy = match p.potion_policy.as_str() {
        "Disabled" => SolverPotionPolicy::Disabled,
        "Smart" => SolverPotionPolicy::Smart,
        "RequireAtLeastOne" => SolverPotionPolicy::RequireAtLeastOne,
        other => {
            return Err((
                "policy.potionPolicy",
                format!("unsupported potionPolicy '{other}'"),
            ));
        }
    };
    let theft_policy = match p.theft_policy.as_deref() {
        None | Some("Ignore") => SolverTheftPolicy::Ignore,
        Some("PreserveResources") => SolverTheftPolicy::PreserveResources,
        Some(other) => {
            return Err((
                "policy.theftPolicy",
                format!("unsupported theftPolicy '{other}'"),
            ));
        }
    };

    let mut potion_directives = Vec::with_capacity(p.potion_directives.len());
    let mut seen_directive_keys = BTreeSet::new();
    for d in &p.potion_directives {
        if d.slot < 0 {
            return Err((
                "policy.potionDirectives",
                format!("negative potion directive slot {}", d.slot),
            ));
        }
        let pid = PotionId::from_model_id_str(d.potion_id.trim()).ok_or_else(|| {
            (
                "policy.potionDirectives",
                format!("unknown potionId '{}'", d.potion_id),
            )
        })?;
        let directive = match d.directive.as_str() {
            "Smart" => SolverPotionDirective::Smart,
            "Force" => SolverPotionDirective::Force,
            "Disabled" | "Forbid" => SolverPotionDirective::Disabled,
            other => {
                return Err((
                    "policy.potionDirectives",
                    format!("unsupported potion directive '{other}'"),
                ));
            }
        };
        if !seen_directive_keys.insert((d.slot as usize, pid)) {
            return Err((
                "policy.potionDirectives",
                format!("duplicate potion directive {}@{}", d.potion_id, d.slot),
            ));
        }
        potion_directives.push(PotionSlotDirective {
            slot: d.slot as usize,
            potion_id: pid,
            directive,
        });
    }

    let mut potion_hp_threshold_overrides = BTreeMap::new();
    for (k, &v) in &p.potion_hp_threshold_overrides {
        let pid = PotionId::from_model_id_str(k.trim()).ok_or_else(|| {
            (
                "policy.potionHpThresholdOverrides",
                format!("unknown potionId '{k}'"),
            )
        })?;
        if !(0..=100).contains(&v) {
            return Err((
                "policy.potionHpThresholdOverrides",
                format!("potionHpThresholdOverrides['{k}']={v} must be in 0..=100"),
            ));
        }
        potion_hp_threshold_overrides.insert(pid, v);
    }

    let mut relic_counter_rules = Vec::with_capacity(p.relic_counter_rules.len());
    let mut seen_relic_ids = BTreeSet::new();
    for r in &p.relic_counter_rules {
        let id = RelicCounterId::from_str_name(r.id.trim()).ok_or_else(|| {
            (
                "policy.relicCounterRules",
                format!("unsupported relic counter rule '{}'", r.id),
            )
        })?;
        if !seen_relic_ids.insert(id) {
            return Err((
                "policy.relicCounterRules",
                format!("duplicate relic counter rule '{}'", r.id),
            ));
        }
        if r.minimum < 0
            || r.maximum < r.minimum
            || r.maximum >= id.period()
            || !(0..=1000).contains(&r.hp_allowance)
            || !(1..=3).contains(&r.priority)
        {
            return Err((
                "policy.relicCounterRules",
                format!("out-of-range relic counter rule '{}'", r.id),
            ));
        }
        relic_counter_rules.push(RelicCounterRule {
            id,
            enabled: r.enabled,
            minimum: r.minimum,
            maximum: r.maximum,
            hp_allowance: r.hp_allowance,
            priority: r.priority,
        });
    }

    let gb = &p.growth_budgets;
    for (name, val) in [
        ("handOfGreed", gb.hand_of_greed),
        ("theHunt", gb.the_hunt),
        ("feed", gb.feed),
        ("royalties", gb.royalties),
        ("alchemize", gb.alchemize),
        ("geneticAlgorithm", gb.genetic_algorithm),
        ("theScythe", gb.the_scythe),
        ("goopy", gb.goopy),
        ("forbiddenGrimoire", gb.forbidden_grimoire),
        ("madScience", gb.mad_science),
        ("showOff", gb.show_off),
    ] {
        if !(0..=1000).contains(&val) {
            return Err((
                "policy.growthBudgets",
                format!("growth budget {name}={val} must be in 0..=1000"),
            ));
        }
    }
    if gb.show_off != 0 {
        return Err((
            "policy.growthBudgets.showOff",
            "ShowOff growth budget is not supported".to_owned(),
        ));
    }
    if let Some(tp) = &gb.third_party {
        if tp.values().any(|&v| v != 0) {
            return Err((
                "policy.growthBudgets.thirdParty",
                "non-zero third-party growth budgets are not supported".to_owned(),
            ));
        }
    }
    let growth_budgets = sts2_kernel::GrowthCounters {
        hand_of_greed: gb.hand_of_greed,
        the_hunt: gb.the_hunt,
        feed: gb.feed,
        royalties: gb.royalties,
        alchemize: gb.alchemize,
        genetic_algorithm: gb.genetic_algorithm,
        the_scythe: gb.the_scythe,
        goopy: gb.goopy,
        forbidden_grimoire: gb.forbidden_grimoire,
        mad_science: gb.mad_science,
    };

    if let Some(limit) = p.brightest_flame_max_hp_loss_limit {
        if !(0..=1000).contains(&limit) {
            return Err((
                "policy.brightestFlameMaxHpLossLimit",
                format!("brightestFlameMaxHpLossLimit {limit} must be in 0..=1000"),
            ));
        }
    }

    let act_transition_boss_hp_strategy = parse_boss_hp_strategy(
        p.act_transition_boss_hp_strategy.as_deref(),
        "policy.actTransitionBossHpStrategy",
    )?;
    let final_boss_hp_strategy = parse_boss_hp_strategy(
        p.final_boss_hp_strategy.as_deref(),
        "policy.finalBossHpStrategy",
    )?;

    if let Some(pf) = p.potion_free_beam_width {
        if pf <= 0 {
            return Err((
                "policy.potionFreeBeamWidth",
                "potionFreeBeamWidth must be positive".to_owned(),
            ));
        }
    }
    if let Some(pb) = p.potion_beam_width {
        if pb <= 0 {
            return Err((
                "policy.potionBeamWidth",
                "potionBeamWidth must be positive".to_owned(),
            ));
        }
    }
    let beam_width = if p.beam_width > 0 {
        p.beam_width as usize
    } else if let (Some(pf), Some(pb)) = (p.potion_free_beam_width, p.potion_beam_width) {
        (pf + pb).max(1) as usize
    } else {
        return Err(("policy.beamWidth", "beamWidth must be positive".to_owned()));
    };

    if p.max_expanded_nodes < 1 {
        return Err((
            "policy.maxExpandedNodes",
            "maxExpandedNodes must be positive".to_owned(),
        ));
    }
    if p.max_card_branches_per_node < 1 {
        return Err((
            "policy.maxCardBranchesPerNode",
            "maxCardBranchesPerNode must be positive".to_owned(),
        ));
    }
    if p.max_pile_choice_branches_per_action < 1 {
        return Err((
            "policy.maxPileChoiceBranchesPerAction",
            "maxPileChoiceBranchesPerAction must be positive".to_owned(),
        ));
    }
    if p.max_hand_choice_branches_per_action < 1 {
        return Err((
            "policy.maxHandChoiceBranchesPerAction",
            "maxHandChoiceBranchesPerAction must be positive".to_owned(),
        ));
    }
    if p.soft_time_budget_milliseconds <= 0
        || p.soft_time_budget_milliseconds > MAX_SOFT_TIME_BUDGET_MS
    {
        return Err((
            "policy.softTimeBudgetMilliseconds",
            format!(
                "softTimeBudgetMilliseconds ({}) must be in 1..={MAX_SOFT_TIME_BUDGET_MS}",
                p.soft_time_budget_milliseconds
            ),
        ));
    }

    if let Some(ver) = p.portfolio_options_version {
        if ver != 1 && ver != 2 {
            return Err((
                "policy.portfolioOptionsVersion",
                format!("unsupported portfolioOptionsVersion {ver}"),
            ));
        }
    }
    let effective_portfolio_version = p.portfolio_options_version.unwrap_or(1);
    let has_v2_options = p.use_novelty_portfolio
        || p.adaptive_novelty_refinement == Some(true)
        || p.use_early_turn_exploration
        || p.early_turn_exploration_depth.is_some_and(|d| d > 0)
        || p.early_turn_exploration_budget_milliseconds
            .is_some_and(|b| b > 0)
        || p.beam_width_portfolio_widths.is_some()
        || p.beam_width_portfolio_plain_baseline_member == Some(false)
        || p.offensive_refinement_portfolio == Some(true)
        || p.bounded_offensive_refinement_portfolio == Some(true)
        || p.reallocated_refinement_portfolio == Some(false)
        || p.stop_portfolio_at_hp_target == Some(false)
        || p.novelty_search.is_some()
        || p.novelty_budget.is_some()
        || p.portfolio_scheduling_mode.is_some();
    if effective_portfolio_version < 2 && has_v2_options {
        return Err((
            "policy.portfolioOptionsVersion",
            "v2 portfolio options require portfolioOptionsVersion >= 2".to_owned(),
        ));
    }

    if let Some(ws) = &p.beam_width_portfolio_widths {
        if ws.len() > 16 || ws.iter().any(|&w| w < 1) {
            return Err((
                "policy.beamWidthPortfolioWidths",
                "invalid beamWidthPortfolioWidths".to_owned(),
            ));
        }
    }
    if p.offensive_refinement_portfolio == Some(true)
        && p.bounded_offensive_refinement_portfolio == Some(true)
    {
        return Err((
            "policy.offensiveRefinementPortfolio",
            "offensiveRefinementPortfolio and boundedOffensiveRefinementPortfolio cannot both be true"
                .to_owned(),
        ));
    }

    let portfolio_scheduling_mode = match p.portfolio_scheduling_mode.as_deref() {
        None | Some("Sequential") => PortfolioSchedulingMode::Sequential,
        Some("Parallel") => PortfolioSchedulingMode::Parallel,
        Some(other) => {
            return Err((
                "policy.portfolioSchedulingMode",
                format!("unsupported portfolioSchedulingMode '{other}'"),
            ));
        }
    };

    let novelty_options = match &p.novelty_search {
        Some(ns) => {
            if !(1..=2).contains(&ns.width)
                || ns.familiar_allowance < 0
                || ns.max_open < 1
                || ns.max_novelty_entries < 1
                || ns.max_actions < 1
                || ns.max_turns < 1
            {
                return Err((
                    "policy.noveltySearch",
                    "noveltySearch options contain out-of-range values".to_owned(),
                ));
            }
            NoveltySearchOptions {
                width: ns.width as usize,
                familiar_allowance: ns.familiar_allowance as usize,
                max_open: ns.max_open as usize,
                max_novelty_entries: ns.max_novelty_entries as usize,
                max_actions: ns.max_actions as usize,
                max_turns: ns.max_turns,
            }
        }
        None => NoveltySearchOptions::default(),
    };

    let novelty_budget = match &p.novelty_budget {
        Some(nb) => {
            if nb.time_divisor < 2 || nb.maximum_milliseconds < 1 || nb.maximum_expanded_nodes < 1 {
                return Err((
                    "policy.noveltyBudget",
                    "noveltyBudget options contain out-of-range values".to_owned(),
                ));
            }
            NoveltyPortfolioBudget {
                time_divisor: nb.time_divisor,
                maximum_milliseconds: nb.maximum_milliseconds as u64,
                maximum_expanded_nodes: nb.maximum_expanded_nodes as usize,
            }
        }
        None => NoveltyPortfolioBudget::default(),
    };

    if let Some(depth) = p.early_turn_exploration_depth {
        if !(0..=8).contains(&depth) {
            return Err((
                "policy.earlyTurnExplorationDepth",
                format!("earlyTurnExplorationDepth {depth} must be in 0..=8"),
            ));
        }
    }
    if let Some(etc_ms) = p.early_turn_exploration_budget_milliseconds {
        if etc_ms < 0 {
            return Err((
                "policy.earlyTurnExplorationBudgetMilliseconds",
                format!("earlyTurnExplorationBudgetMilliseconds cannot be negative ({etc_ms})"),
            ));
        }
    }
    let effective_etc_depth = if p.use_early_turn_exploration {
        p.early_turn_exploration_depth.unwrap_or(2)
    } else {
        p.early_turn_exploration_depth.unwrap_or(0)
    };
    if effective_etc_depth > 0
        && p.early_turn_exploration_budget_milliseconds
            .is_some_and(|b| b < 1)
    {
        return Err((
            "policy.earlyTurnExplorationBudgetMilliseconds",
            "earlyTurnExplorationBudgetMilliseconds must be positive when depth > 0".to_owned(),
        ));
    }

    Ok(ValidatedHostPolicyParts {
        potion_policy,
        theft_policy,
        potion_directives,
        potion_hp_threshold_overrides,
        relic_counter_rules,
        growth_budgets,
        act_transition_boss_hp_strategy,
        final_boss_hp_strategy,
        beam_width,
        portfolio_scheduling_mode,
        novelty_options,
        novelty_budget,
        effective_etc_depth,
    })
}

fn map_policy(
    req: &HostSolveRequest,
    p: &HostPolicyDto,
    effective_dop: usize,
) -> Result<SearchPolicy, (&'static str, String)> {
    let parts = validate_and_parse_host_policy(p)?;
    let mut novelty_budget = parts.novelty_budget;
    let mut budget_ms = p
        .soft_time_budget_milliseconds
        .max(req.search_budget_milliseconds)
        .max(1) as u64;
    let mut etc_budget_ms = p
        .early_turn_exploration_budget_milliseconds
        .unwrap_or(0)
        .max(0) as u64;
    if req.overall_timeout_milliseconds > 0 {
        let overall_cap_ms = req.overall_timeout_milliseconds as u64;
        budget_ms = budget_ms.min(overall_cap_ms).max(1);
        if etc_budget_ms > 0 {
            etc_budget_ms = etc_budget_ms.min(overall_cap_ms).max(1);
        }
        novelty_budget.maximum_milliseconds =
            novelty_budget.maximum_milliseconds.min(overall_cap_ms).max(1);
    }

    Ok(SearchPolicy {
        beam_width: parts.beam_width,
        max_nodes: p.max_expanded_nodes as usize,
        time_budget_ms: budget_ms,
        allow_potions: parts.potion_policy != SolverPotionPolicy::Disabled
            || parts
                .potion_directives
                .iter()
                .any(|d| d.directive != SolverPotionDirective::Disabled),
        allow_random_cards: true,
        max_degree_of_parallelism: effective_dop,
        potion_policy: parts.potion_policy,
        potion_directives: parts.potion_directives,
        potion_hp_threshold_overrides: parts.potion_hp_threshold_overrides,
        predict_potion_reward: p.predict_potion_reward,
        potion_reward_replacement_hp_credit: req.potion_reward_replacement_hp_credit,
        relic_strategy_enabled: p.relic_strategy_enabled,
        relic_counter_rules: parts.relic_counter_rules,
        growth_budgets: parts.growth_budgets,
        brightest_flame_max_hp_loss_limit: p.brightest_flame_max_hp_loss_limit,
        initial_brightest_flame_max_hp_spent: req
            .initial_brightest_flame_max_hp_spent
            .unwrap_or(0)
            .max(0),
        ignore_long_term_rewards: p.ignore_long_term_rewards,
        act_transition_boss_hp_strategy: parts.act_transition_boss_hp_strategy,
        final_boss_hp_strategy: parts.final_boss_hp_strategy,
        is_non_final_act3_boss: req.is_non_final_act3_boss.unwrap_or(false),
        prior_battle_hp_lost: req.prior_battle_hp_lost.max(0),
        theft_policy: parts.theft_policy,
        use_beam_width_portfolio: p.use_beam_width_portfolio,
        beam_width_portfolio_widths: p
            .beam_width_portfolio_widths
            .as_ref()
            .map(|ws| ws.iter().map(|&w| w as usize).collect()),
        beam_width_portfolio_plain_baseline_member: p
            .beam_width_portfolio_plain_baseline_member
            .unwrap_or(true),
        reallocated_refinement_portfolio: p.reallocated_refinement_portfolio.unwrap_or(true),
        offensive_refinement_portfolio: p.offensive_refinement_portfolio.unwrap_or(false),
        bounded_offensive_refinement_portfolio: p
            .bounded_offensive_refinement_portfolio
            .unwrap_or(false),
        stop_portfolio_at_hp_target: p.stop_portfolio_at_hp_target.unwrap_or(true),
        portfolio_scheduling_mode: parts.portfolio_scheduling_mode,
        use_novelty_search: p.use_novelty_portfolio,
        adaptive_novelty_refinement: p.adaptive_novelty_refinement.unwrap_or(false),
        novelty_options: parts.novelty_options,
        novelty_budget,
        early_turn_exploration_depth: parts.effective_etc_depth,
        early_turn_exploration_budget_ms: etc_budget_ms,
        use_boss_tempo_search: false,
        acceptable_battle_hp_loss: p.acceptable_battle_hp_loss.max(0),
        stop_at_acceptable_battle_hp_loss: p.stop_at_acceptable_battle_hp_loss,
        potion_free_beam_width: p.potion_free_beam_width.map(|v| v as usize),
        potion_beam_width: p.potion_beam_width.map(|v| v as usize),
        max_turns: if req.live_state.room_type == "Boss" { 40 } else { 28 },
        max_card_branches_per_node: if (32..64).contains(&p.max_card_branches_per_node) {
            64
        } else {
            p.max_card_branches_per_node as usize
        },
        max_pile_choice_branches_per_action: p.max_pile_choice_branches_per_action as usize,
        max_hand_choice_branches_per_action: p.max_hand_choice_branches_per_action as usize,
        ..Default::default()
    })
}

fn eligibility_ineligible(
    code: &str,
    field_path: Option<&str>,
    detail: impl Into<String>,
) -> HostEligibilityResponseDto {
    HostEligibilityResponseDto {
        abi_version: ABI_VERSION as i32,
        eligible: false,
        failure_code: Some(code.to_owned()),
        field_path: field_path.map(str::to_owned),
        detail: Some(detail.into()),
    }
}

pub fn assess_eligibility_v1_json(req_json: &[u8]) -> HostEligibilityResponseDto {
    let req: HostEligibilityRequestDto = match serde_json::from_slice(req_json) {
        Ok(r) => r,
        Err(e) => {
            return eligibility_ineligible(
                "invalid_request",
                None,
                format!("invalid eligibility request JSON: {e}"),
            );
        }
    };
    if req.abi_version != ABI_VERSION as i32 {
        return eligibility_ineligible(
            "abi_version_mismatch",
            Some("abiVersion"),
            format!(
                "unsupported ABI version {}; expected {}",
                req.abi_version, ABI_VERSION
            ),
        );
    }

    if let Some(host) = &req.host {
        if let Some(live_ver) = host.live_game_version.as_deref() {
            let trimmed = live_ver.trim();
            if !trimmed.is_empty() && trimmed != SUPPORTED_GAME_VERSION {
                return eligibility_ineligible(
                    "game_version_mismatch",
                    Some("host.liveGameVersion"),
                    format!(
                        "Live game version '{trimmed}' does not match Rust combat kernel '{SUPPORTED_GAME_VERSION}'."
                    ),
                );
            }
        }
        if !host.is_in_progress
            || host.current_side != "Player"
            || !host.is_singleplayer
            || host.player_count != 1
        {
            return eligibility_ineligible(
                "live_combat_precondition",
                Some("host"),
                "Rust combat kernel requires single-player active combat on the player turn.",
            );
        }
        if !host.has_concrete_run_state || host.run_player_count != 1 {
            return eligibility_ineligible(
                "live_combat_precondition",
                Some("host.runPlayerCount"),
                "Rust combat kernel requires a concrete single-player RunState.",
            );
        }
        let game_mode = host.game_mode.as_deref().unwrap_or("");
        if !SUPPORTED_GAME_MODES.contains(&game_mode) {
            return eligibility_ineligible(
                "non_standard_mode",
                Some("host.gameMode"),
                format!("Game mode {game_mode} routes to HotKernel."),
            );
        }
        for mod_name in &host.modifier_class_names {
            if !SUPPORTED_VANILLA_MODIFIERS.contains(&mod_name.as_str()) {
                return eligibility_ineligible(
                    "modifiers_present",
                    Some("host.modifierClassNames"),
                    format!("Combat or run has unsupported modifier {mod_name}."),
                );
            }
        }
        let room_type = host.room_type.as_deref().unwrap_or("");
        if !SUPPORTED_ROOM_TYPES.contains(&room_type) {
            return eligibility_ineligible(
                "encounter_unmapped",
                Some("host.roomType"),
                format!("Encounter room type '{room_type}' is outside mapped vanilla combat rooms."),
            );
        }
        if host.player_phase.as_deref() != Some("Play") {
            return eligibility_ineligible(
                "live_combat_precondition",
                Some("host.playerPhase"),
                "Player combat state is missing or not in PlayerTurnPhase.Play.",
            );
        }
        if host.test_subject_kills < 0 || host.wongo_points < 0 {
            return eligibility_ineligible(
                "extra_field_unsupported",
                Some("host"),
                "Run or player extra fields contain state outside Rust combat kernel support.",
            );
        }
    }

    if let Some(flags) = &req.policy_flags {
        if flags.verify_incremental_search {
            return eligibility_ineligible(
                "policy_unsupported",
                Some("policyFlags.verifyIncrementalSearch"),
                "VerifyIncrementalSearch runs on HotKernel.",
            );
        }
        if flags.measure_phase_performance {
            return eligibility_ineligible(
                "policy_unsupported",
                Some("policyFlags.measurePhasePerformance"),
                "MeasurePhasePerformance runs on HotKernel.",
            );
        }
        if flags.include_turn_setup {
            return eligibility_ineligible(
                "policy_unsupported",
                Some("policyFlags.includeTurnSetup"),
                "IncludeTurnSetup runs on HotKernel.",
            );
        }
        if flags.transposition_pruning_disabled_mask != 0 {
            return eligibility_ineligible(
                "policy_unsupported",
                Some("policyFlags.transpositionPruningDisabledMask"),
                "TranspositionPruningDisabledMask is not supported by Rust combat kernel.",
            );
        }
        if flags.show_off_growth_budget != 0 || flags.has_nonzero_third_party_growth {
            return eligibility_ineligible(
                "policy_unsupported",
                Some("policyFlags"),
                "ShowOff or third-party GrowthBudgets are nonzero and not supported by Rust combat kernel.",
            );
        }
    }

    if let Some(policy_val) = &req.policy {
        let policy_dto: HostPolicyDto = match serde_json::from_value(policy_val.clone()) {
            Ok(p) => p,
            Err(e) => {
                return eligibility_ineligible(
                    "policy_unsupported",
                    Some("policy"),
                    format!("unsupported or invalid host policy JSON: {e}"),
                );
            }
        };
        if let Err((field, msg)) = validate_and_parse_host_policy(&policy_dto) {
            return eligibility_ineligible("policy_unsupported", Some(field), msg);
        }
    }

    HostEligibilityResponseDto {
        abi_version: ABI_VERSION as i32,
        eligible: true,
        failure_code: None,
        field_path: None,
        detail: None,
    }
}

fn sum_alive_enemy_hp(state: &BattleState) -> i32 {
    state
        .enemy_handles
        .iter()
        .filter_map(|&h| state.creature(h))
        .filter(|c| c.is_alive())
        .map(|c| c.current_hp.max(0))
        .sum()
}

fn count_alive_enemies(state: &BattleState) -> i32 {
    state
        .enemy_handles
        .iter()
        .filter_map(|&h| state.creature(h))
        .filter(|c| c.is_alive())
        .count() as i32
}

fn resolve_target_index_and_combat_id(
    state: &BattleState,
    target_handle: Option<i32>,
) -> Result<(i32, Option<u32>), String> {
    let Some(th) = target_handle else {
        return Ok((-1, None));
    };
    let ch = CreatureHandle(th as u32);
    if let Some(pos) = state.enemy_handles.iter().position(|&h| h == ch) {
        let cid = state.creature(ch).and_then(|c| c.combat_id);
        return Ok((pos as i32, cid));
    }
    if let Some(pos) = state.ally_handles.iter().position(|&h| h == ch) {
        let cid = state.creature(ch).and_then(|c| c.combat_id);
        return Ok((-2 - pos as i32, cid));
    }
    Err(format!("target handle {th} not found in active roster"))
}

fn identify_source_pile<'a>(
    state: &'a BattleState,
    req: &ChoiceRequest,
) -> (&'static str, Option<&'a [CardHandle]>) {
    let fallback = match req.source_pile {
        PileType::Hand => ("Hand", Some(state.player.hand.as_slice())),
        PileType::Draw => ("Draw", Some(state.player.draw.as_slice())),
        PileType::Discard => ("Discard", Some(state.player.discard.as_slice())),
        PileType::Exhaust => ("Exhaust", Some(state.player.exhaust.as_slice())),
        _ => ("None", None),
    };
    if req.candidates.is_empty() {
        return fallback;
    }
    let all_in = |pile: &[CardHandle]| -> bool {
        req.candidates.iter().all(|c| pile.contains(c))
    };
    if all_in(&state.player.hand) {
        return ("Hand", Some(&state.player.hand));
    }
    if all_in(&state.player.draw) {
        return ("Draw", Some(&state.player.draw));
    }
    if all_in(&state.player.discard) {
        return ("Discard", Some(&state.player.discard));
    }
    if all_in(&state.player.exhaust) {
        return ("Exhaust", Some(&state.player.exhaust));
    }
    fallback
}

fn count_preceding_matching_card(
    state: &BattleState,
    list: &[CardHandle],
    target: CardHandle,
) -> i32 {
    let Some(target_card) = state.card(target) else {
        return -1;
    };
    let mut count = 0i32;
    for &h in list {
        if h == target {
            return count;
        }
        if let Some(c) = state.card(h) {
            if c.id == target_card.id && c.upgrade_level == target_card.upgrade_level {
                count += 1;
            }
        }
    }
    -1
}

#[derive(Default)]
struct TurnAcc {
    hp_lost: i32,
    hp_recovered: i32,
    enemy_hp_lost: i32,
    max_block: i32,
    actual_block: i32,
    energy_left: i32,
    potion_count: i32,
    potion_strategic_cost: i32,
    combat_ended: bool,
}

fn replay_solution_trace(
    root: &BattleState,
    sol: &sts2_search::InCombatSolveResponse,
    search_policy: &SearchPolicy,
    prior_battle_hp_lost: i32,
    effective_dop: i32,
    content: &(impl ContentDispatcher + ?Sized),
) -> Result<HostResultDto, String> {
    let mut sim = root.clone();
    let root_turn = root.player.turn_number.max(1);
    let root_initial_cum_hp_lost = root.player.cumulative_hp_lost;
    let root_initial_hp = root.player.current_hp;
    let root_shuffle_counter = root.run_rngs.get(RunRngType::Shuffle).counter;
    let root_baseline = RootEvalBaseline::from_state_with_policy(root, content, search_policy);
    let renewable_rock = root_baseline.renewable_potion_shaped_rock;
    let allow_paid_optional = search_policy.potion_policy != SolverPotionPolicy::Disabled;
    let potion_hp_threshold_overrides = &search_policy.potion_hp_threshold_overrides;

    let mut turn_accs: BTreeMap<i32, TurnAcc> = BTreeMap::new();
    turn_accs.insert(
        root_turn,
        TurnAcc {
            max_block: sim.player.block,
            actual_block: sim.player.block,
            energy_left: sim.player.energy,
            ..Default::default()
        },
    );

    let mut traced_actions = Vec::with_capacity(sol.actions.len());
    let mut potion_uses = Vec::new();
    let mut action_turns = BTreeSet::new();
    let mut explicit_potion_count = 0i32;
    let mut total_potion_count = 0i32;
    let mut optional_paid_potion_count = 0i32;
    let mut optional_potion_strategic_cost = 0i32;
    let mut raw_potion_strategic_cost = 0i32;
    let mut used_potion_slot_mask = 0u16;
    let mut ambergris_count = 0i32;

    for action in &sol.actions {
        if !sim.is_in_progress {
            return Err("replay encountered action after combat ended".to_owned());
        }

        let turn_before = sim.player.turn_number.max(1);
        let round_before = sim.round_number;
        let hp_lost_before = sim.player.cumulative_hp_lost;
        let hp_before = sim.player.current_hp;
        let block_before = sim.player.block;
        let energy_before = sim.player.energy;
        let raw_enemy_hp_before = sum_alive_enemy_hp(&sim);
        let slots_before = sim.player.potion_slots.clone();
        let generated_mask_before = sim.player.combat_generated_potion_mask;
        let alive_before: Vec<(u32, CreatureHandle)> = sim
            .enemy_handles
            .iter()
            .filter_map(|&h| {
                let c = sim.creature(h)?;
                if c.is_alive() {
                    c.combat_id.map(|cid| (cid, h))
                } else {
                    None
                }
            })
            .collect();

        let (
            kind_str,
            card_id_str,
            card_occurrence,
            card_upgrade_level,
            card_enchantment_id,
            target_index,
            target_combat_id,
            potion_id_str,
            potion_slot_i32,
            action_choices_vec,
        ) = match action {
            PlannedAction::TurnSetup { choices } => (
                "TurnSetup".to_owned(),
                String::new(),
                0,
                0,
                String::new(),
                -1,
                None,
                String::new(),
                -1,
                choices.clone().unwrap_or_default(),
            ),
            PlannedAction::PlayCard {
                card_handle,
                target_handle,
                choices,
            } => {
                let ch = CardHandle(*card_handle as u32);
                let card = sim
                    .card(ch)
                    .ok_or_else(|| format!("missing card handle {card_handle} during trace"))?;
                let cid_entry = card.id.model_entry().to_owned();
                let upg = card.upgrade_level;
                let ench_entry = sim
                    .card_ext(card.ext_index)
                    .and_then(|e| e.enchantment.as_ref())
                    .map(|en| en.id.model_entry().to_owned())
                    .unwrap_or_default();
                let mut occ = 0i32;
                let mut found_in_hand = false;
                for &hh in &sim.player.hand {
                    if hh == ch {
                        found_in_hand = true;
                        break;
                    }
                    if sim.card(hh).is_some_and(|hc| hc.id == card.id) {
                        occ += 1;
                    }
                }
                if !found_in_hand {
                    return Err(format!("card '{cid_entry}'#{card_handle} not found in hand"));
                }
                let (t_idx, t_cid) = resolve_target_index_and_combat_id(&sim, *target_handle)?;
                (
                    "PlayCard".to_owned(),
                    cid_entry,
                    occ,
                    upg,
                    ench_entry,
                    t_idx,
                    t_cid,
                    String::new(),
                    -1,
                    choices.clone().unwrap_or_default(),
                )
            }
            PlannedAction::UsePotion {
                potion_slot,
                potion_id,
                target_handle,
                choices,
            } => {
                let (t_idx, t_cid) = resolve_target_index_and_combat_id(&sim, *target_handle)?;
                let pid_entry = potion_id.model_entry().to_owned();
                (
                    "UsePotion".to_owned(),
                    String::new(),
                    0,
                    0,
                    String::new(),
                    t_idx,
                    t_cid,
                    pid_entry,
                    *potion_slot as i32,
                    choices.clone().unwrap_or_default(),
                )
            }
            PlannedAction::EndTurn { choices } => (
                "EndTurn".to_owned(),
                String::new(),
                0,
                0,
                String::new(),
                -1,
                None,
                String::new(),
                -1,
                choices.clone().unwrap_or_default(),
            ),
        };

        let explicit_potion_classification = if let PlannedAction::UsePotion {
            potion_slot,
            potion_id,
            ..
        } = action
        {
            let cls = try_classify_potion_use_for_pass(
                &sim,
                *potion_slot,
                *potion_id,
                search_policy,
                Some(&root_baseline),
                allow_paid_optional,
                renewable_rock,
            )
            .ok_or_else(|| {
                format!(
                    "UsePotion '{}'@{} rejected by potion policy during trace replay",
                    potion_id.model_entry(),
                    potion_slot
                )
            })?;
            Some((*potion_slot, *potion_id, cls))
        } else {
            None
        };

        let mut empty_q: SmallVec<[Vec<usize>; 2]> = SmallVec::new();
        let mut step_outcome = match action {
            PlannedAction::TurnSetup { .. } => {
                let Some(pending) = sim.pending.as_ref() else {
                    return Err("TurnSetup action encountered with no pending choice".to_owned());
                };
                Ok(StepOutcome::NeedsChoice(Box::new(pending.request.clone())))
            }
            PlannedAction::PlayCard {
                card_handle,
                target_handle,
                ..
            } => CombatEngine::play_card(
                &mut sim,
                content,
                CardHandle(*card_handle as u32),
                target_handle.map(|h| CreatureHandle(h as u32)),
                &mut empty_q,
            ),
            PlannedAction::UsePotion {
                potion_slot,
                target_handle,
                ..
            } => CombatEngine::use_potion(
                &mut sim,
                content,
                *potion_slot,
                target_handle.map(|h| CreatureHandle(h as u32)),
                &mut empty_q,
            ),
            PlannedAction::EndTurn { .. } => CombatEngine::end_player_turn(&mut sim, content),
        }
        .map_err(|e| format!("trace execution error: {e}"))?;

        let mut choice_iter = action_choices_vec.into_iter();
        let mut traced_choices = Vec::new();
        while let StepOutcome::NeedsChoice(choice_req) = step_outcome {
            let sel_indices = choice_iter
                .next()
                .ok_or_else(|| "missing planned choice indices during trace".to_owned())?;
            let timing = if sim.current_side == CombatSide::Enemy {
                "EnemyTurn"
            } else if sim.player.turn_number > turn_before || sim.round_number > round_before {
                "PlayerTurnStart"
            } else if matches!(action, PlannedAction::EndTurn { .. })
                || matches!(
                    sim.player.phase,
                    PlayerTurnPhase::End | PlayerTurnPhase::AutoPostPlay
                )
            {
                "PlayerTurnEnd"
            } else {
                match choice_req.timing {
                    ChoiceTiming::Action => "Action",
                    ChoiceTiming::PlayerTurnEnd => "PlayerTurnEnd",
                    ChoiceTiming::EnemyTurn => "EnemyTurn",
                    ChoiceTiming::PlayerTurnStart => "PlayerTurnStart",
                }
            };
            let source_id = choice_req
                .source_id
                .rsplit_once('.')
                .map_or(choice_req.source_id.as_ref(), |(_, entry)| entry)
                .to_owned();
            let (source_pile_name, matching_pile) = identify_source_pile(&sim, &choice_req);
            let mut card_tokens = Vec::with_capacity(sel_indices.len());
            for &opt_idx in &sel_indices {
                let &cand_h = choice_req
                    .candidates
                    .get(opt_idx)
                    .ok_or_else(|| format!("choice index {opt_idx} out of bounds"))?;
                let cand_card = sim
                    .card(cand_h)
                    .ok_or_else(|| format!("choice card handle {:?} missing", cand_h))?;
                let opt_occ = count_preceding_matching_card(&sim, &choice_req.candidates, cand_h);
                let src_occ = match matching_pile {
                    Some(pile) => count_preceding_matching_card(&sim, pile, cand_h),
                    None => -1,
                };
                card_tokens.push(HostChoiceCardTokenDto {
                    card_id: cand_card.id.model_entry().to_owned(),
                    upgrade_level: cand_card.upgrade_level,
                    option_occurrence: opt_occ.max(0),
                    source_occurrence: src_occ,
                    state_key: None,
                });
            }
            traced_choices.push(HostChoiceTraceDto {
                timing: timing.to_owned(),
                source_id,
                source_pile: source_pile_name.to_owned(),
                cards: card_tokens,
            });
            step_outcome = CombatEngine::resume_choice(&mut sim, content, &sel_indices)
                .map_err(|e| format!("trace resume_choice error: {e}"))?;
        }
        if choice_iter.next().is_some() {
            return Err("unused planned choice indices remained after trace action".to_owned());
        }

        // Capture both explicit UsePotion and any automatic potion consumption (e.g., FairyInABottle).
        let explicit_slot = match action {
            PlannedAction::UsePotion { potion_slot, .. } => Some(*potion_slot),
            _ => None,
        };
        if let Some((potion_slot, potion_id, cls)) = explicit_potion_classification {
            explicit_potion_count += 1;
            total_potion_count += 1;
            let slot_cost = if potion_slot < 16 && root_baseline.root_slot_costs[potion_slot] >= 0 {
                root_baseline.root_slot_costs[potion_slot] as i32
            } else {
                PotionValuationRegistry::strategic_hp_cost_for_root(
                    potion_id,
                    renewable_rock,
                    root.player.max_hp,
                    potion_hp_threshold_overrides,
                )
            };
            if !cls.is_generated {
                used_potion_slot_mask |= cls.root_potion_slot_bit;
                if potion_id == PotionId::Ambergris {
                    ambergris_count += 1;
                }
                raw_potion_strategic_cost += slot_cost;
                if !cls.is_forced && cls.optional_paid_count_delta > 0 {
                    optional_paid_potion_count += i32::from(cls.optional_paid_count_delta);
                    optional_potion_strategic_cost += cls.optional_paid_cost_delta;
                }
            }
            potion_uses.push(HostPotionUseDto {
                id: potion_id.model_entry().to_owned(),
                turn: Some(turn_before),
                slot: Some(potion_slot as i32),
            });
            let acc = turn_accs.entry(turn_before).or_default();
            acc.potion_count += 1;
            acc.potion_strategic_cost += slot_cost;
        }
        for (slot_idx, (before_opt, after_opt)) in slots_before
            .iter()
            .zip(sim.player.potion_slots.iter())
            .enumerate()
        {
            if explicit_slot == Some(slot_idx) {
                continue;
            }
            if let (Some(pid), None) = (before_opt, after_opt) {
                total_potion_count += 1;
                let is_gen = slot_idx < 16 && (generated_mask_before & (1u16 << slot_idx)) != 0;
                if !is_gen {
                    if slot_idx < 16 {
                        used_potion_slot_mask |= 1u16 << slot_idx;
                    }
                    let auto_cost = if slot_idx < 16 && root_baseline.root_slot_costs[slot_idx] >= 0
                    {
                        root_baseline.root_slot_costs[slot_idx] as i32
                    } else {
                        PotionValuationRegistry::strategic_hp_cost_for_root(
                            *pid,
                            renewable_rock,
                            root.player.max_hp,
                            potion_hp_threshold_overrides,
                        )
                    };
                    raw_potion_strategic_cost += auto_cost;
                }
                if *pid == PotionId::FairyInABottle {
                    potion_uses.push(HostPotionUseDto {
                        id: pid.model_entry().to_owned(),
                        turn: Some(turn_before),
                        slot: Some(slot_idx as i32),
                    });
                    let acc = turn_accs.entry(turn_before).or_default();
                    acc.potion_count += 1;
                    acc.potion_strategic_cost +=
                        PotionValuationRegistry::strategic_hp_cost_with_overrides(
                            *pid,
                            renewable_rock,
                            potion_hp_threshold_overrides,
                        );
                }
            }
        }

        let mut killed_ids = Vec::new();
        for (cid, eh) in alive_before {
            if sim.escaped_handles.contains(&eh) {
                continue;
            }
            if sim.creature(eh).is_some_and(|c| c.is_dead()) {
                killed_ids.push(cid);
            }
        }

        action_turns.insert(turn_before);
        traced_actions.push(HostActionTraceDto {
            turn: turn_before,
            kind: kind_str,
            card_id: card_id_str,
            card_occurrence,
            card_upgrade_level,
            card_enchantment_id,
            target_index,
            target_combat_id,
            potion_id: potion_id_str,
            potion_slot: potion_slot_i32,
            choices: traced_choices,
            flashed_relic_ids: Vec::new(),
            killed_enemy_combat_ids: killed_ids,
        });

        let hp_loss_delta = (sim.player.cumulative_hp_lost - hp_lost_before).max(0);
        let hp_recovered_delta = (sim.player.current_hp - hp_before + hp_loss_delta).max(0);
        let enemy_hp_loss_delta = (raw_enemy_hp_before - sum_alive_enemy_hp(&sim)).max(0);
        let turn_advanced = matches!(action, PlannedAction::EndTurn { .. })
            || sim.player.turn_number > turn_before;

        {
            let acc = turn_accs.entry(turn_before).or_default();
            acc.hp_lost += hp_loss_delta;
            acc.hp_recovered += hp_recovered_delta;
            acc.enemy_hp_lost += enemy_hp_loss_delta;
            if turn_advanced {
                acc.actual_block = block_before;
                acc.energy_left = energy_before;
                acc.max_block = acc.max_block.max(block_before);
            } else {
                acc.actual_block = sim.player.block;
                acc.energy_left = sim.player.energy;
                acc.max_block = acc.max_block.max(sim.player.block);
            }
            if !sim.is_in_progress {
                acc.combat_ended = sim.won && sim.has_living_player_creature();
            }
        }
        if sim.is_in_progress && turn_advanced {
            let next_turn = sim.player.turn_number.max(1);
            turn_accs.entry(next_turn).or_insert_with(|| TurnAcc {
                max_block: sim.player.block,
                actual_block: sim.player.block,
                energy_left: sim.player.energy,
                ..Default::default()
            });
        }
    }

    let turn_outcomes: Vec<HostTurnOutcomeDto> = if traced_actions.is_empty() {
        let acc = turn_accs.get(&root_turn).cloned().unwrap_or_default();
        vec![HostTurnOutcomeDto {
            turn: root_turn,
            hp_lost: acc.hp_lost,
            hp_recovered: acc.hp_recovered,
            enemy_hp_lost: acc.enemy_hp_lost,
            sold_hp: 0,
            max_block: acc.max_block,
            actual_block: acc.actual_block,
            energy_left: acc.energy_left,
            potion_count: acc.potion_count,
            potion_strategic_cost: acc.potion_strategic_cost,
            combat_ended: acc.combat_ended,
        }]
    } else {
        action_turns
            .iter()
            .map(|&t| {
                let acc = turn_accs.get(&t).cloned().unwrap_or_default();
                HostTurnOutcomeDto {
                    turn: t,
                    hp_lost: acc.hp_lost,
                    hp_recovered: acc.hp_recovered,
                    enemy_hp_lost: acc.enemy_hp_lost,
                    sold_hp: 0,
                    max_block: acc.max_block,
                    actual_block: acc.actual_block,
                    energy_left: acc.energy_left,
                    potion_count: acc.potion_count,
                    potion_strategic_cost: acc.potion_strategic_cost,
                    combat_ended: acc.combat_ended,
                }
            })
            .collect()
    };

    let player_dead = !sim.has_living_player_creature() || sim.player.current_hp <= 0;
    let is_event_defeat = !player_dead && sim.battleworn_dummy_timed_out;
    let all_enemies_dead = sim.won && !player_dead && !is_event_defeat;
    let post_root_hp_loss = (sim.player.cumulative_hp_lost - root_initial_cum_hp_lost).max(0);
    let post_root_recovered =
        (sim.player.current_hp - root_initial_hp + post_root_hp_loss).max(0);
    let projected_battle_hp_lost = prior_battle_hp_lost + post_root_hp_loss;
    let final_turn = sim.player.turn_number.max(1);
    let combat_ended_turn = if all_enemies_dead {
        Some(final_turn)
    } else {
        None
    };
    let death_turn = if player_dead { Some(final_turn) } else { None };
    let only_death_routes = player_dead && !all_enemies_dead;
    let won = !traced_actions.is_empty() && all_enemies_dead;
    let post_combat_relic_heal = ActEndingBossPolicy::ranked_post_combat_relic_heal(
        root_baseline.post_combat_relic_heal,
        won,
        sim.player.current_hp,
        sim.player.max_hp.max(1),
    );
    let fast_terminal = evaluate_fast(&sim, content, &root_baseline, None);
    let end_max_hp = sim.player.max_hp.max(1);
    let net_persistent_hp_delta_centi = ActEndingBossPolicy::compute_net_persistent_hp_delta_centi(
        sim.player.current_hp,
        post_combat_relic_heal,
        root_baseline.initial_player_hp,
        end_max_hp,
        root_baseline.initial_player_max_hp,
        fast_terminal.death_save_hp_restored,
        fast_terminal.strategic_hp_credit,
        root_baseline.boss_hp_relief,
        root_baseline.ignore_long_term_rewards,
        i32::from(fast_terminal.feed_count) * root_baseline.feed_max_hp_per_kill,
    );
    let net_potion_opportunity_cost_centi =
        PotionUsePolicy::compute_net_potion_opportunity_cost_centi(
            optional_potion_strategic_cost,
            optional_paid_potion_count,
            i32::from(fast_terminal.alchemize_count),
            i32::from(fast_terminal.empty_potion_slots),
            &root_baseline,
        );
    let strategic_hp_deficit =
        ActEndingBossPolicy::round_centi_to_hp(-net_persistent_hp_delta_centi);
    let optional_potion_whole_hp = if net_potion_opportunity_cost_centi > 0 {
        ActEndingBossPolicy::round_centi_to_hp(net_potion_opportunity_cost_centi).max(1)
    } else {
        0
    };
    let search_boundary = if is_event_defeat {
        "EventDefeat"
    } else if all_enemies_dead || player_dead {
        "None"
    } else {
        match sol.stats.termination.as_str() {
            "EventDefeat" => "EventDefeat",
            "TimeLimit" => "TimeLimit",
            "TurnLimit" => "TurnLimit",
            _ => "NodeLimit",
        }
    };
    let confidence = if only_death_routes {
        "DeathOnly"
    } else if combat_ended_turn.is_some() || is_event_defeat {
        "Complete"
    } else {
        "Bounded"
    };
    let has_risk = !all_enemies_dead && !is_event_defeat && search_boundary != "None";
    let shuffles_crossed = (sim.run_rngs.get(RunRngType::Shuffle).counter - root_shuffle_counter).max(0);
    let mut enemy_hp = sum_alive_enemy_hp(&sim);
    if is_event_defeat {
        let escaped_hp: i32 = sim
            .escaped_handles
            .iter()
            .filter_map(|&h| sim.creature(h))
            .map(|c| c.current_hp.max(0))
            .sum();
        enemy_hp += escaped_hp;
    }

    let canonical_action_count = traced_actions.len().min(u16::MAX as usize) as u16;
    let canonical_score = if player_dead || is_event_defeat || all_enemies_dead {
        compute_terminal_rank_score_with_centi(
            &fast_terminal,
            &root_baseline,
            net_potion_opportunity_cost_centi,
            canonical_action_count,
        )
        .round() as i64
    } else {
        let full_terminal = evaluate_full(&sim, content, &fast_terminal, &root_baseline);
        compute_beam_rank_score_with_centi(
            &fast_terminal,
            &full_terminal,
            &root_baseline,
            false,
            false,
            None,
            EvalMode::Balanced,
            net_potion_opportunity_cost_centi,
            canonical_action_count,
        )
        .round() as i64
    };

    let terminal = HostTerminalSnapshotDto {
        player_dead,
        all_enemies_dead,
        player_hp: sim.player.current_hp,
        player_max_hp: sim.player.max_hp,
        cumulative_player_hp_lost: post_root_hp_loss,
        recovered_player_hp: post_root_recovered,
        projected_player_hp: sim.player.current_hp,
        player_block: sim.player.block,
        enemy_hp,
        alive_enemy_count: count_alive_enemies(&sim),
        energy: sim.player.energy,
        stars: sim.player.stars,
        hand_count: sim.player.hand.len() as i32,
        outstanding_stolen_resource: 0,
        turn: final_turn,
        shuffles_crossed,
        post_combat_relic_heal,
        projected_battle_hp_lost,
        combat_ended_turn,
        death_turn,
        only_death_routes,
        confidence: confidence.to_owned(),
        search_boundary: search_boundary.to_owned(),
        has_risk,
        explicit_potion_count: Some(explicit_potion_count),
        total_potion_count: Some(total_potion_count),
        optional_paid_potion_count: Some(optional_paid_potion_count),
        optional_potion_strategic_cost: Some(optional_potion_strategic_cost),
        raw_potion_strategic_cost: Some(raw_potion_strategic_cost),
        used_potion_slot_mask: Some(used_potion_slot_mask),
        ambergris_count: Some(ambergris_count),
        net_persistent_hp_delta_centi: Some(net_persistent_hp_delta_centi),
        net_potion_opportunity_cost_centi: Some(net_potion_opportunity_cost_centi),
        strategic_hp_deficit: Some(strategic_hp_deficit),
        optional_potion_whole_hp: Some(optional_potion_whole_hp),
        score: Some(canonical_score),
    };

    Ok(HostResultDto {
        actions: traced_actions,
        turn_outcomes,
        terminal,
        potion_uses,
        expanded_nodes: sol.nodes_expanded as i64,
        search_elapsed_milliseconds: sol.stats.elapsed_ms as f64,
        expanded_parents: Some(sol.nodes_expanded as i64),
        transition_count: Some(sol.stats.transition_count as i64),
        choice_replay_attempts: Some(sol.stats.choice_replay_attempts as i64),
        observed_peak_parallelism: Some(effective_dop),
        active_phase_label: Some("RustKernel".to_owned()),
    })
}

impl Clone for TurnAcc {
    fn clone(&self) -> Self {
        Self {
            hp_lost: self.hp_lost,
            hp_recovered: self.hp_recovered,
            enemy_hp_lost: self.enemy_hp_lost,
            max_block: self.max_block,
            actual_block: self.actual_block,
            energy_left: self.energy_left,
            potion_count: self.potion_count,
            potion_strategic_cost: self.potion_strategic_cost,
            combat_ended: self.combat_ended,
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn import_live_state_with_host_meta(
    mut live_state: LiveStateJson,
    character_id: &str,
    ascension: u8,
    game_mode: &str,
    dominion_id: Option<&str>,
    run_model_ids: &[String],
    encounter_is_weak: bool,
    initial_encounter_monster_count: usize,
    total_floor: i32,
    act_index: i32,
    map_col: i32,
    map_row: i32,
    has_murderous_modifier: bool,
    stop_before_player_turn_start: bool,
    content: &(impl ContentDispatcher + ?Sized),
) -> Result<BattleState, (&'static str, Option<&'static str>, String)> {
    live_state.character_id = Some(character_id.to_owned());
    live_state.ascension = ascension;
    live_state.game_mode = Some(game_mode.to_owned());
    live_state.dominion_id = dominion_id.map(str::to_owned);
    live_state.run_model_ids = run_model_ids
        .iter()
        .filter(|id| {
            let entry = id
                .strip_prefix("RUN.")
                .or_else(|| id.strip_prefix("RUN_MODEL."))
                .unwrap_or(id.as_str());
            !matches!(entry, "MULTIPLAYER_SCALING_MODEL" | "MULTIPLAYER_SCALING")
        })
        .cloned()
        .collect();
    live_state.encounter_is_weak = encounter_is_weak;
    live_state.initial_encounter_monster_count = initial_encounter_monster_count;
    live_state.total_floor = total_floor;
    live_state.has_murderous_modifier = has_murderous_modifier;

    let mut root_state = import_live_state(&live_state, content).map_err(|e| match e.kind() {
        KernelErrorKind::Unsupported { kind, id } => {
            (map_unsupported_code(kind), None, format!("unsupported {kind}: {id}"))
        }
        _ => ("failed", Some("liveState"), e.to_string()),
    })?;
    {
        let ctx = Arc::make_mut(&mut root_state.static_ctx);
        ctx.act_index = act_index;
        ctx.map_col = map_col;
        ctx.map_row = map_row;
        ctx.stop_before_player_turn_start = stop_before_player_turn_start;
    }
    Ok(root_state)
}

fn describe_active_enemy_moves(state: &BattleState) -> String {
    let mut parts = Vec::new();
    for &eh in &state.enemy_handles {
        let Some(c) = state.creature(eh) else {
            continue;
        };
        if !c.is_alive() {
            continue;
        }
        let monster_entry = c.monster_id.map_or("?", |m| m.model_entry());
        let move_id = c
            .monster
            .as_ref()
            .and_then(|m| m.next_move_id.as_deref())
            .unwrap_or("null");
        parts.push(format!("{monster_entry}:{move_id}"));
    }
    parts.join(",")
}

#[inline]
fn normalize_choice_source_entry(s: &str) -> &str {
    s.rsplit_once('.').map_or(s, |(_, entry)| entry)
}

#[inline]
fn actual_choice_timing_label(state: &BattleState, req: &ChoiceRequest) -> &'static str {
    if state.current_side == CombatSide::Enemy {
        "EnemyTurn"
    } else {
        match req.timing {
            ChoiceTiming::Action | ChoiceTiming::PlayerTurnEnd => "PlayerTurnEnd",
            ChoiceTiming::EnemyTurn => "EnemyTurn",
            ChoiceTiming::PlayerTurnStart => "PlayerTurnStart",
        }
    }
}

enum EndTurnChoiceResolveError {
    Mismatch(String),
    StateKeyFallback(String),
}

fn card_extension_equivalent(a: Option<&CardExtension>, b: Option<&CardExtension>) -> bool {
    fn is_empty_ext(ext: &CardExtension) -> bool {
        ext.local_energy_modifiers.is_empty()
            && ext.enchantment.is_none()
            && ext.private_fields.iter_raw().next().is_none()
    }
    match (a, b) {
        (None, None) => true,
        (Some(ea), None) => is_empty_ext(ea),
        (None, Some(eb)) => is_empty_ext(eb),
        (Some(ea), Some(eb)) => ea == eb,
    }
}

fn cards_have_equivalent_non_clone_state(
    state: &BattleState,
    a: &CardInst,
    b: &CardInst,
) -> bool {
    a.id == b.id
        && a.upgrade_level == b.upgrade_level
        && a.affliction == b.affliction
        && a.deck_card_handle.is_some() == b.deck_card_handle.is_some()
        && a.local_keywords == b.local_keywords
        && a.canonical_base_energy_cost == b.canonical_base_energy_cost
        && a.base_energy_cost == b.base_energy_cost
        && a.keywords_added_from_outside == b.keywords_added_from_outside
        && a.keywords_removed_from_outside == b.keywords_removed_from_outside
        && a.temp_flags == b.temp_flags
        && a.captured_energy_x_value == b.captured_energy_x_value
        && a.base_replay_count == b.base_replay_count
        && a.temp_star_cost_override_this_turn == b.temp_star_cost_override_this_turn
        && a.temp_cost_override_this_turn == b.temp_cost_override_this_turn
        && a.temp_cost_override_this_turn_or_until_played
            == b.temp_cost_override_this_turn_or_until_played
        && a.temp_cost_override_this_combat == b.temp_cost_override_this_combat
        && a.transform_into_after_play == b.transform_into_after_play
        && card_extension_equivalent(state.card_ext(a.ext_index), state.card_ext(b.ext_index))
}

fn cards_have_equivalent_instance_state(state: &BattleState, a: &CardInst, b: &CardInst) -> bool {
    if !cards_have_equivalent_non_clone_state(state, a, b) {
        return false;
    }
    match (a.clone_of_handle.get(), b.clone_of_handle.get()) {
        (None, None) => true,
        (Some(ha), Some(hb)) => {
            ha == hb
                || state
                    .card(ha)
                    .zip(state.card(hb))
                    .is_some_and(|(sa, sb)| cards_have_equivalent_non_clone_state(state, sa, sb))
        }
        _ => false,
    }
}

fn resolve_end_turn_choice_candidates(
    state: &BattleState,
    req: &ChoiceRequest,
    tokens: &[HostChoiceCardTokenDto],
) -> Result<Vec<usize>, EndTurnChoiceResolveError> {
    let (_, matching_pile) = identify_source_pile(state, req);
    let mut used = vec![false; req.candidates.len()];
    let mut selected = Vec::with_capacity(tokens.len());

    for tok in tokens {
        if let Some(sk) = tok.state_key.as_deref() {
            let expected_prefix = format!("{}+{}|", tok.card_id, tok.upgrade_level);
            if !sk.starts_with(&expected_prefix) {
                return Err(EndTurnChoiceResolveError::Mismatch(format!(
                    "choice token '{}'@{} has inconsistent stateKey prefix for '{}'",
                    tok.card_id, tok.upgrade_level, req.source_id
                )));
            }
        }

        let mut all_matching: Vec<usize> = Vec::new();
        let mut unused_matching: Vec<usize> = Vec::new();
        let mut exact_src: Option<usize> = None;
        let mut exact_opt: Option<usize> = None;

        for (cand_idx, &cand_h) in req.candidates.iter().enumerate() {
            let Some(card) = state.card(cand_h) else {
                continue;
            };
            if card.id.model_entry() != tok.card_id || card.upgrade_level != tok.upgrade_level {
                continue;
            }
            all_matching.push(cand_idx);
            if used[cand_idx] {
                continue;
            }
            unused_matching.push(cand_idx);
            let opt_occ = count_preceding_matching_card(state, &req.candidates, cand_h);
            if exact_opt.is_none() && tok.option_occurrence >= 0 && opt_occ == tok.option_occurrence
            {
                exact_opt = Some(cand_idx);
            }
            if let Some(pile) = matching_pile {
                let src_occ = count_preceding_matching_card(state, pile, cand_h);
                if exact_src.is_none()
                    && tok.source_occurrence >= 0
                    && src_occ == tok.source_occurrence
                {
                    exact_src = Some(cand_idx);
                }
            }
        }

        let mismatch_err = || {
            EndTurnChoiceResolveError::Mismatch(format!(
                "choice token '{}'@{} (src={}, opt={}) missing or occurrence mismatched for '{}'",
                tok.card_id,
                tok.upgrade_level,
                tok.source_occurrence,
                tok.option_occurrence,
                req.source_id
            ))
        };

        let has_src = tok.source_occurrence >= 0;
        let has_opt = tok.option_occurrence >= 0;
        let picked = if matching_pile.is_some() {
            match (has_src, has_opt) {
                (true, true) => match (exact_src, exact_opt) {
                    (Some(s), Some(o)) if s == o => Some(s),
                    _ => None,
                },
                (true, false) => exact_src,
                (false, true) => exact_opt,
                (false, false) => (unused_matching.len() == 1).then(|| unused_matching[0]),
            }
        } else {
            match (has_src, has_opt) {
                (true, true) => exact_opt.filter(|&o| o == tok.source_occurrence as usize),
                (false, true) => exact_opt,
                (true, false) => {
                    let target = tok.source_occurrence as usize;
                    unused_matching.contains(&target).then_some(target)
                }
                (false, false) => (unused_matching.len() == 1).then(|| unused_matching[0]),
            }
        }
        .ok_or_else(mismatch_err)?;

        if all_matching.len() > 1 {
            if let Some(first_c) = state.card(req.candidates[all_matching[0]]) {
                let all_equivalent = all_matching[1..].iter().all(|&idx| {
                    state
                        .card(req.candidates[idx])
                        .is_some_and(|other| cards_have_equivalent_instance_state(state, first_c, other))
                });
                if !all_equivalent {
                    return Err(EndTurnChoiceResolveError::StateKeyFallback(format!(
                        "choice token '{}'@{} has non-equivalent duplicate candidates requiring host StateKey matching for '{}'",
                        tok.card_id, tok.upgrade_level, req.source_id
                    )));
                }
            }
        }

        used[picked] = true;
        selected.push(picked);
    }

    Ok(selected)
}

fn end_turn_risk_error(
    outcome: &str,
    failure_code: &str,
    msg: impl Into<String>,
) -> HostEndTurnRiskResponseDto {
    HostEndTurnRiskResponseDto {
        abi_version: ABI_VERSION as i32,
        outcome: outcome.to_owned(),
        failure_code: Some(failure_code.to_owned()),
        error: Some(msg.into()),
        hp_before: 0,
        hp_after: 0,
        hp_lost: 0,
        player_dead: false,
        monster_moves: None,
    }
}

pub fn eval_end_turn_risk_v1_json(req_json: &[u8]) -> HostEndTurnRiskResponseDto {
    let req: HostEndTurnRiskRequestDto = match serde_json::from_slice(req_json) {
        Ok(r) => r,
        Err(e) => {
            return end_turn_risk_error(
                "Failed",
                "invalid_request",
                format!("invalid end-turn risk request JSON: {e}"),
            );
        }
    };
    if req.abi_version != ABI_VERSION as i32 {
        return end_turn_risk_error(
            "Failed",
            "abi_version_mismatch",
            format!(
                "unsupported ABI version {}; expected {}",
                req.abi_version, ABI_VERSION
            ),
        );
    }

    let content = Sts2Content;
    let mut state = match import_live_state_with_host_meta(
        req.live_state,
        &req.character_id,
        req.ascension,
        &req.game_mode,
        req.dominion_id.as_deref(),
        &req.run_model_ids,
        req.encounter_is_weak,
        req.initial_encounter_monster_count,
        req.total_floor,
        req.act_index,
        req.map_col,
        req.map_row,
        req.has_murderous_modifier,
        true,
        &content,
    ) {
        Ok(s) => s,
        Err((code, _field, msg)) => {
            let outcome = if code == "failed" {
                "Failed"
            } else {
                "CapabilityMiss"
            };
            let fcode = if code == "failed" {
                "live_capture_error"
            } else {
                code
            };
            return end_turn_risk_error(outcome, fcode, msg);
        }
    };

    let hp_before = state.player.current_hp;
    let hp_lost_before = state.player.cumulative_hp_lost;
    let monster_moves = describe_active_enemy_moves(&state);
    let has_well_laid_plans = state.player_creature().is_some_and(|c| {
        c.powers
            .iter()
            .any(|p| p.id == PowerId::WellLaidPlansPower && p.amount > 0)
    });

    let mut prompt_queue: VecDeque<&HostEndTurnChoiceDto> = req
        .turn_start_choices
        .iter()
        .filter(|c| c.timing == "PlayerTurnEnd" || c.timing == "EnemyTurn")
        .filter(|c| {
            !(c.timing == "PlayerTurnEnd"
                && (c.source_id == "WELL_LAID_PLANS"
                    || c.source_id == "WELL_LAID_PLANS_POWER"
                    || (c.source_id.is_empty()
                        && c.effect == "ApplyRetain"
                        && has_well_laid_plans)))
        })
        .collect();
    let mut card_cursor = 0usize;

    let mut step_res = match CombatEngine::end_player_turn(&mut state, &content) {
        Ok(o) => o,
        Err(e) => match e.kind() {
            KernelErrorKind::Unsupported { kind, id } => {
                return end_turn_risk_error(
                    "CapabilityMiss",
                    map_unsupported_code(kind),
                    format!("unsupported {kind}: {id}"),
                );
            }
            _ => return end_turn_risk_error("Failed", "execution_error", e.to_string()),
        },
    };

    let mut guards = 0usize;
    while let StepOutcome::NeedsChoice(choice_req) = step_res {
        guards += 1;
        if guards > 32 {
            return end_turn_risk_error(
                "Failed",
                "choice_limit_exceeded",
                "end-turn risk evaluation exceeded maximum nested choice resumes",
            );
        }

        let actual_timing = actual_choice_timing_label(&state, &choice_req);
        let actual_source = normalize_choice_source_entry(&choice_req.source_id);
        let (actual_pile, _) = identify_source_pile(&state, &choice_req);

        let Some(&current) = prompt_queue.front() else {
            return end_turn_risk_error(
                "Failed",
                "missing_choice",
                format!(
                    "end-turn evaluation required choice '{}' ({actual_timing}/{actual_pile}) not present in turnStartChoices",
                    actual_source
                ),
            );
        };

        if current.timing != actual_timing {
            return end_turn_risk_error(
                "Failed",
                "choice_mismatch",
                format!(
                    "end-turn choice timing mismatch: expected '{actual_timing}', got '{}'",
                    current.timing
                ),
            );
        }
        if normalize_choice_source_entry(&current.source_id) != actual_source {
            return end_turn_risk_error(
                "Failed",
                "choice_mismatch",
                format!(
                    "end-turn choice source mismatch: expected '{actual_source}', got '{}'",
                    current.source_id
                ),
            );
        }
        if current.source_pile != actual_pile {
            return end_turn_risk_error(
                "Failed",
                "choice_mismatch",
                format!(
                    "end-turn choice pile mismatch for '{actual_source}': expected '{actual_pile}', got '{}'",
                    current.source_pile
                ),
            );
        }

        let sel_indices: Vec<usize> = if current.cards.is_empty() {
            if card_cursor != 0 || choice_req.min_count > 0 {
                return end_turn_risk_error(
                    "Failed",
                    "choice_mismatch",
                    format!(
                        "end-turn choice '{actual_source}' requires at least {} card(s) but received empty selection",
                        choice_req.min_count
                    ),
                );
            }
            prompt_queue.pop_front();
            card_cursor = 0;
            Vec::new()
        } else {
            let remaining = current.cards.len().saturating_sub(card_cursor);
            let take_count = choice_req.max_count.max(1).min(remaining);
            if take_count < choice_req.min_count {
                return end_turn_risk_error(
                    "Failed",
                    "choice_mismatch",
                    format!(
                        "end-turn choice '{actual_source}' requires {}..={} card(s), remaining {remaining}",
                        choice_req.min_count, choice_req.max_count
                    ),
                );
            }
            let slice = &current.cards[card_cursor..card_cursor + take_count];
            let resolved = match resolve_end_turn_choice_candidates(&state, &choice_req, slice) {
                Ok(v) => v,
                Err(EndTurnChoiceResolveError::Mismatch(msg)) => {
                    return end_turn_risk_error("Failed", "choice_mismatch", msg);
                }
                Err(EndTurnChoiceResolveError::StateKeyFallback(msg)) => {
                    return end_turn_risk_error("CapabilityMiss", "choice_state_key_fallback", msg);
                }
            };
            card_cursor += take_count;
            if card_cursor >= current.cards.len() {
                prompt_queue.pop_front();
                card_cursor = 0;
            }
            resolved
        };

        step_res = match CombatEngine::resume_choice(&mut state, &content, &sel_indices) {
            Ok(o) => o,
            Err(e) => match e.kind() {
                KernelErrorKind::Unsupported { kind, id } => {
                    return end_turn_risk_error(
                        "CapabilityMiss",
                        map_unsupported_code(kind),
                        format!("unsupported {kind}: {id}"),
                    );
                }
                _ => return end_turn_risk_error("Failed", "execution_error", e.to_string()),
            },
        };
    }

    if !prompt_queue.is_empty() {
        return end_turn_risk_error(
            "Failed",
            "choice_mismatch",
            format!(
                "unconsumed turnStartChoices remained after end-turn evaluation ({} remaining)",
                prompt_queue.len()
            ),
        );
    }

    let hp_after = state.player.current_hp;
    let hp_lost = (state.player.cumulative_hp_lost - hp_lost_before).max(0);
    let player_dead = !state.has_living_player_creature() || hp_after <= 0;

    HostEndTurnRiskResponseDto {
        abi_version: ABI_VERSION as i32,
        outcome: "Succeeded".to_owned(),
        failure_code: None,
        error: None,
        hp_before,
        hp_after,
        hp_lost,
        player_dead,
        monster_moves: Some(monster_moves),
    }
}

pub fn solve_in_combat_host_v1_json(
    req_json: &[u8],
    cancel: &AtomicBool,
    progress_cb: Option<&(dyn Fn(&HostProgressDto) + Sync)>,
) -> HostSolveResponse {
    solve_in_combat_host_v1_json_with_hook(req_json, cancel, progress_cb, || {})
}

fn solve_in_combat_host_v1_json_with_hook<F: FnOnce()>(
    req_json: &[u8],
    cancel: &AtomicBool,
    progress_cb: Option<&(dyn Fn(&HostProgressDto) + Sync)>,
    post_search_hook: F,
) -> HostSolveResponse {
    let started = Instant::now();
    let req: HostSolveRequest = match serde_json::from_slice(req_json) {
        Ok(r) => r,
        Err(e) => {
            return failed_resp(None, format!("invalid host request JSON: {e}"), 1, 0.0);
        }
    };

    if req.abi_version != ABI_VERSION as i32 {
        return failed_resp(
            Some("abiVersion"),
            format!(
                "unsupported ABI version {}; expected {}",
                req.abi_version, ABI_VERSION
            ),
            1,
            started.elapsed().as_secs_f64() * 1000.0,
        );
    }
    if req.request_id.trim().is_empty() {
        return failed_resp(
            Some("requestId"),
            "requestId cannot be empty",
            1,
            started.elapsed().as_secs_f64() * 1000.0,
        );
    }
    if req.character_id.trim().is_empty() {
        return failed_resp(
            Some("characterId"),
            "characterId cannot be empty",
            1,
            started.elapsed().as_secs_f64() * 1000.0,
        );
    }
    if req.game_mode.trim().is_empty() {
        return failed_resp(
            Some("gameMode"),
            "gameMode cannot be empty",
            1,
            started.elapsed().as_secs_f64() * 1000.0,
        );
    }
    if req.prior_battle_hp_lost < 0 {
        return failed_resp(
            Some("priorBattleHpLost"),
            "priorBattleHpLost cannot be negative",
            1,
            started.elapsed().as_secs_f64() * 1000.0,
        );
    }
    if req.search_budget_milliseconds < 0 || req.search_budget_milliseconds > MAX_SOFT_TIME_BUDGET_MS
    {
        return capability_miss_resp(
            "policy_unsupported",
            Some("searchBudgetMilliseconds"),
            format!(
                "searchBudgetMilliseconds ({}) must be in 0..={MAX_SOFT_TIME_BUDGET_MS}",
                req.search_budget_milliseconds
            ),
            1,
            started.elapsed().as_secs_f64() * 1000.0,
        );
    }

    let hw = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(1);
    let effective_dop = (req.max_degree_of_parallelism.max(1) as usize)
        .min(hw)
        .clamp(1, 16);
    let dop_i32 = effective_dop as i32;

    let policy_dto: HostPolicyDto = match serde_json::from_value(req.policy.clone()) {
        Ok(p) => p,
        Err(e) => {
            let msg = e.to_string();
            if msg.contains("unknown field") {
                return capability_miss_resp(
                    "policy_unsupported",
                    Some("policy"),
                    format!("unsupported policy field: {msg}"),
                    dop_i32,
                    started.elapsed().as_secs_f64() * 1000.0,
                );
            }
            return failed_resp(
                Some("policy"),
                format!("invalid host policy JSON: {msg}"),
                dop_i32,
                started.elapsed().as_secs_f64() * 1000.0,
            );
        }
    };

    let mut search_policy = match map_policy(&req, &policy_dto, effective_dop) {
        Ok(p) => p,
        Err((field, msg)) => {
            return capability_miss_resp(
                "policy_unsupported",
                Some(field),
                msg,
                dop_i32,
                started.elapsed().as_secs_f64() * 1000.0,
            );
        }
    };

    let content = Sts2Content;
    let root_state = match import_live_state_with_host_meta(
        req.live_state,
        &req.character_id,
        req.ascension,
        &req.game_mode,
        req.dominion_id.as_deref(),
        &req.run_model_ids,
        req.encounter_is_weak,
        req.initial_encounter_monster_count,
        req.total_floor,
        req.act_index,
        req.map_col,
        req.map_row,
        req.has_murderous_modifier,
        false,
        &content,
    ) {
        Ok(s) => s,
        Err((code, field, msg)) => {
            if code == "failed" {
                return failed_resp(
                    field,
                    msg,
                    dop_i32,
                    started.elapsed().as_secs_f64() * 1000.0,
                );
            }
            return capability_miss_resp(
                code,
                field,
                msg,
                dop_i32,
                started.elapsed().as_secs_f64() * 1000.0,
            );
        }
    };

    let root_turn = root_state.player.turn_number.max(1);
    let prior_loss = req.prior_battle_hp_lost;
    let forward_progress = |p: &SearchProgress| {
        if let Some(cb) = progress_cb {
            cb(&HostProgressDto {
                expanded_nodes: p.nodes_expanded as i64,
                max_turn_reached: p.current_turn.max(root_turn),
                elapsed_milliseconds: p.elapsed_ms as f64,
                current_best_projected_hp_loss: prior_loss + p.best_hp_lost.unwrap_or(0),
                current_best_won: p.best_won,
                current_best_combat_ended_turn: None,
                current_best_potion_count: 0,
                current_best: None,
                expanded_parents: Some(p.nodes_expanded as i64),
                transition_count: Some(p.transition_count as i64),
                choice_replay_attempts: Some(p.choice_replay_attempts as i64),
                observed_peak_parallelism: Some(dop_i32),
                active_phase_label: Some("RustKernel".to_owned()),
            });
        }
    };
    let progress_ref: Option<&(dyn Fn(&SearchProgress) + Sync)> =
        progress_cb.map(|_| &forward_progress as &(dyn Fn(&SearchProgress) + Sync));

    if req.overall_timeout_milliseconds > 0 {
        let overall_cap_ms = req.overall_timeout_milliseconds as u64;
        let elapsed_before_search_ms = started.elapsed().as_millis() as u64;
        if elapsed_before_search_ms >= overall_cap_ms {
            return timed_out_resp(
                "The Rust combat kernel exceeded overallTimeoutMilliseconds before starting search.",
                dop_i32,
                started.elapsed().as_secs_f64() * 1000.0,
            );
        }
        let remaining_overall_ms = (overall_cap_ms - elapsed_before_search_ms).max(1);
        search_policy.time_budget_ms = search_policy.time_budget_ms.min(remaining_overall_ms).max(1);
        if search_policy.early_turn_exploration_budget_ms > 0 {
            search_policy.early_turn_exploration_budget_ms = search_policy
                .early_turn_exploration_budget_ms
                .min(remaining_overall_ms)
                .max(1);
        }
        search_policy.novelty_budget.maximum_milliseconds = search_policy
            .novelty_budget
            .maximum_milliseconds
            .min(remaining_overall_ms)
            .max(1);
    }

    let sol = match SearchEngine.solve_state_with_controls(
        &root_state,
        &search_policy,
        &content,
        cancel,
        progress_ref,
    ) {
        Ok(s) => s,
        Err(e) => match e.kind() {
            KernelErrorKind::Unsupported { kind, id } => {
                return capability_miss_resp(
                    map_unsupported_code(kind),
                    None,
                    format!("unsupported {kind}: {id}"),
                    dop_i32,
                    started.elapsed().as_secs_f64() * 1000.0,
                );
            }
            KernelErrorKind::PotionPolicyUnsatisfied(msg) => {
                return failed_with_code_resp(
                    Some("hard_potion_policy_unsatisfied"),
                    Some("policy.potionPolicy"),
                    msg.clone(),
                    dop_i32,
                    started.elapsed().as_secs_f64() * 1000.0,
                );
            }
            _ => {
                return failed_resp(
                    None,
                    e.to_string(),
                    dop_i32,
                    started.elapsed().as_secs_f64() * 1000.0,
                );
            }
        },
    };

    let is_cancelled_before_replay =
        cancel.load(Ordering::Relaxed) || sol.stats.termination == "Cancelled";
    post_search_hook();
    if !is_cancelled_before_replay
        && req.overall_timeout_milliseconds > 0
        && (started.elapsed().as_secs_f64() * 1000.0) >= req.overall_timeout_milliseconds as f64
    {
        return timed_out_resp(
            format!(
                "The Rust combat kernel exceeded overallTimeoutMilliseconds ({} ms).",
                req.overall_timeout_milliseconds
            ),
            dop_i32,
            started.elapsed().as_secs_f64() * 1000.0,
        );
    }

    let trace_res = replay_solution_trace(
        &root_state,
        &sol,
        &search_policy,
        prior_loss,
        dop_i32,
        &content,
    );
    let elapsed_ms = started.elapsed().as_secs_f64() * 1000.0;
    let is_cancelled = is_cancelled_before_replay || cancel.load(Ordering::Relaxed);

    if is_cancelled {
        let best_so_far = match trace_res {
            Ok(r) if !r.actions.is_empty() => Some(r),
            _ => None,
        };
        return HostSolveResponse {
            abi_version: ABI_VERSION as i32,
            outcome: "Cancelled".to_owned(),
            failure_code: None,
            field_path: None,
            error: Some("The Rust combat kernel search was cancelled.".to_owned()),
            result: None,
            best_so_far,
            effective_degree_of_parallelism: dop_i32,
            total_elapsed_milliseconds: elapsed_ms,
        };
    }

    if req.overall_timeout_milliseconds > 0
        && elapsed_ms >= req.overall_timeout_milliseconds as f64
    {
        return timed_out_resp(
            format!(
                "The Rust combat kernel exceeded overallTimeoutMilliseconds ({} ms).",
                req.overall_timeout_milliseconds
            ),
            dop_i32,
            elapsed_ms,
        );
    }

    match trace_res {
        Ok(result_dto) => HostSolveResponse {
            abi_version: ABI_VERSION as i32,
            outcome: "Succeeded".to_owned(),
            failure_code: None,
            field_path: None,
            error: None,
            result: Some(result_dto),
            best_so_far: None,
            effective_degree_of_parallelism: dop_i32,
            total_elapsed_milliseconds: elapsed_ms,
        },
        Err(msg) => failed_resp(Some("result"), msg, dop_i32, elapsed_ms),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_policy_dto() -> HostPolicyDto {
        serde_json::from_value(serde_json::json!({
            "potionPolicy": "Smart",
            "potionDirectives": [],
            "predictPotionReward": false,
            "relicStrategyEnabled": true,
            "relicCounterRules": [],
            "growthBudgets": {
                "handOfGreed": 0, "theHunt": 0, "feed": 0, "royalties": 0,
                "alchemize": 0, "geneticAlgorithm": 0, "theScythe": 0,
                "goopy": 0, "forbiddenGrimoire": 0, "madScience": 0, "showOff": 0,
                "thirdParty": null
            },
            "brightestFlameMaxHpLossLimit": null,
            "ignoreLongTermRewards": false,
            "actTransitionBossHpStrategy": "ProgressionFirst",
            "finalBossHpStrategy": "ProgressionFirst",
            "acceptableBattleHpLoss": 0,
            "stopAtAcceptableBattleHpLoss": true,
            "useBeamWidthPortfolio": false,
            "useNoveltyPortfolio": false,
            "useEarlyTurnExploration": true,
            "beamWidth": 16,
            "potionFreeBeamWidth": null,
            "potionBeamWidth": null,
            "maxExpandedNodes": 500,
            "maxCardBranchesPerNode": 32,
            "maxPileChoiceBranchesPerAction": 18,
            "maxHandChoiceBranchesPerAction": 24,
            "softTimeBudgetMilliseconds": 10000,
            "theftPolicy": "Ignore",
            "portfolioOptionsVersion": 2,
            "earlyTurnExplorationDepth": 1,
            "earlyTurnExplorationBudgetMilliseconds": 8000,
            "noveltyBudget": {
                "timeDivisor": 2,
                "maximumMilliseconds": 6000,
                "maximumExpandedNodes": 500
            }
        }))
        .unwrap()
    }

    fn sample_req(search_budget_ms: i32, overall_timeout_ms: i32) -> HostSolveRequest {
        serde_json::from_value(serde_json::json!({
            "abiVersion": 1,
            "requestId": "timeout-test",
            "liveState": {
                "encounterId": "FUZZY_WURM_CRAWLER_WEAK",
                "roomType": "Monster",
                "currentSide": "Player",
                "roundNumber": 1,
                "isPlayerExtraTurn": false,
                "goldWasStolen": false,
                "nextCreatureId": 1,
                "runRngSeed": "SEED",
                "runRngs": {},
                "playerRngSeed": 1,
                "playerRngs": {},
                "player": {
                    "currentHp": 80,
                    "maxHp": 80,
                    "block": 0,
                    "cumulativeHpLost": 0,
                    "gold": 0,
                    "maxEnergy": 3,
                    "baseOrbSlotCount": 0,
                    "isActiveForHooks": true,
                    "canUseOrRemovePotions": true,
                    "energy": 3,
                    "stars": 0,
                    "phase": "Play",
                    "turnNumber": 1,
                    "counters": serde_json::to_value(sts2_kernel::PlayerCounters::default()).unwrap(),
                    "handHandles": [],
                    "drawHandles": [],
                    "discardHandles": [],
                    "exhaustHandles": [],
                    "playHandles": [],
                    "deckHandles": [],
                    "potionSlots": [],
                    "orbCapacity": 0,
                    "orbs": [],
                    "arrows": []
                },
                "cards": [],
                "relics": [],
                "creatures": [],
                "allyHandles": [],
                "enemyHandles": []
            },
            "characterId": "IRONCLAD",
            "ascension": 0,
            "gameMode": "Standard",
            "encounterIsWeak": true,
            "initialEncounterMonsterCount": 1,
            "totalFloor": 1,
            "actIndex": 0,
            "mapCol": 0,
            "mapRow": 0,
            "priorBattleHpLost": 0,
            "searchBudgetMilliseconds": search_budget_ms,
            "overallTimeoutMilliseconds": overall_timeout_ms,
            "maxDegreeOfParallelism": 1,
            "policy": {}
        }))
        .unwrap()
    }

    #[test]
    fn map_policy_clamps_search_budgets_to_overall_timeout_when_positive() {
        let dto = sample_policy_dto();

        let clamped_req = sample_req(10_000, 750);
        let clamped = map_policy(&clamped_req, &dto, 1).unwrap();
        assert_eq!(clamped.time_budget_ms, 750);
        assert_eq!(clamped.early_turn_exploration_budget_ms, 750);
        assert_eq!(clamped.novelty_budget.maximum_milliseconds, 750);

        let tiny_req = sample_req(10_000, 1);
        let tiny = map_policy(&tiny_req, &dto, 1).unwrap();
        assert_eq!(tiny.time_budget_ms, 1);
        assert_eq!(tiny.early_turn_exploration_budget_ms, 1);
        assert_eq!(tiny.novelty_budget.maximum_milliseconds, 1);

        let unclamped_req = sample_req(10_000, 0);
        let unclamped = map_policy(&unclamped_req, &dto, 1).unwrap();
        assert_eq!(unclamped.time_budget_ms, 10_000);
        assert_eq!(unclamped.early_turn_exploration_budget_ms, 8_000);
        assert_eq!(unclamped.novelty_budget.maximum_milliseconds, 6_000);
    }

    #[test]
    fn map_policy_normalizes_card_branches_potion_splits_and_four_act_boss() {
        let mut dto = sample_policy_dto();
        dto.use_beam_width_portfolio = true;
        dto.potion_free_beam_width = None;
        dto.potion_beam_width = None;

        let mut req = sample_req(30_000, 0);
        req.act_index = 3;
        req.live_state.room_type = "Boss".to_owned();
        req.is_non_final_act3_boss = Some(true);

        for (configured, expected) in [(24, 24), (32, 64), (48, 64), (64, 64), (72, 72)] {
            dto.max_card_branches_per_node = configured;
            let mapped = map_policy(&req, &dto, 1).unwrap();
            assert_eq!(mapped.max_card_branches_per_node, expected);
            assert!(mapped.use_beam_width_portfolio);
            assert_eq!(mapped.potion_free_beam_width, None);
            assert_eq!(mapped.potion_beam_width, None);
            assert!(mapped.is_non_final_act3_boss);
            assert_eq!(mapped.max_turns, 40);
        }

        req.is_non_final_act3_boss = Some(false);
        let mapped_final = map_policy(&req, &dto, 1).unwrap();
        assert!(!mapped_final.is_non_final_act3_boss);
    }

    fn build_host_test_live_json(
        deck_ids: &[sts2_types::CardId],
        enemy_hp: i32,
        potions: [Option<PotionId>; 3],
        can_use_potions: bool,
        act_index: i32,
        room_type: sts2_types::RoomType,
    ) -> LiveStateJson {
        use sts2_kernel::snapshot::export_live_state;
        use sts2_kernel::{
            CardInst, CardTempFlags, CreatureInst, MonsterInst, OptCardHandle, OptI16,
            PlayerCounters, PlayerInst, RootStaticContext, SemanticHistory,
        };
        use sts2_types::{
            CardKeywords, CharacterId, GameMode, MonsterId, PlayerRngSet, PlayerTurnPhase, Rng,
            RunRngSet,
        };

        let content = Sts2Content;
        let run_rngs = RunRngSet::from_string_seed("HOST_WIRE_TEST");
        let player_rngs = PlayerRngSet::from_seed(run_rngs.seed);
        let pc = CreatureHandle(1);
        let ec = CreatureHandle(2);
        let mut cards = Vec::with_capacity(deck_ids.len());
        let mut deck = Vec::with_capacity(deck_ids.len());
        for (i, &cid) in deck_ids.iter().enumerate() {
            let meta = content.card_meta(cid).unwrap();
            let h = CardHandle((i + 1) as u32);
            deck.push(h);
            cards.push(CardInst {
                handle: h,
                id: cid,
                upgrade_level: 0,
                canonical_base_energy_cost: meta.canonical_energy_cost as i16,
                base_energy_cost: meta.canonical_energy_cost as i16,
                captured_energy_x_value: 0,
                base_replay_count: 0,
                floor_added_to_deck: OptI16::some(1),
                deck_card_handle: OptCardHandle::some(h),
                clone_of_handle: OptCardHandle::NONE,
                temp_star_cost_override_this_turn: OptI16::NONE,
                temp_cost_override_this_turn: OptI16::NONE,
                temp_cost_override_this_turn_or_until_played: OptI16::NONE,
                temp_cost_override_this_combat: OptI16::NONE,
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
        let mut state = BattleState {
            static_ctx: Arc::new(RootStaticContext {
                encounter_id: "FUZZY_WURM_CRAWLER_WEAK".to_owned(),
                encounter_is_weak: true,
                room_type,
                encounter_slots: vec!["slot_0".to_owned()],
                game_mode: GameMode::Standard,
                ascension: 0,
                character_id: CharacterId::Ironclad,
                dominion_id: None,
                act_index,
                total_floor: 1,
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
            next_creature_id: 2,
            initial_encounter_monster_count: 1,
            next_card_handle: (cards.len() + 1) as u32,
            next_creature_handle: 3,
            next_power_handle: 1,
            next_attack_id: 1,
            run_rngs,
            player_rngs,
            player: PlayerInst {
                creature_handle: pc,
                current_hp: 80,
                max_hp: 80,
                block: 0,
                cumulative_hp_lost: 0,
                gold: 0,
                max_energy: 3,
                base_orb_slot_count: 0,
                is_active_for_hooks: true,
                can_use_or_remove_potions: can_use_potions,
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
                deck,
                potion_slots: smallvec::smallvec![potions[0], potions[1], potions[2]],
                combat_generated_potion_mask: 0,
                orb_capacity: 0,
                orbs: Vec::new(),
                arrows: Vec::new(),
                relics: Vec::new(),
                card_or_potion_effect_depth: 0,
                death_save_use_count: 0,
                death_save_relic_hp_restored: 0,
                death_save_potion_hp_restored: 0,
            },
            cards,
            card_extensions: Vec::new(),
            creatures: vec![
                CreatureInst {
                    handle: pc,
                    combat_id: Some(0),
                    side: CombatSide::Player,
                    slot_name: None,
                    is_player: true,
                    pet_owner_player_index: None,
                    monster_id: None,
                    current_hp: 80,
                    max_hp: 80,
                    block: 0,
                    cumulative_hp_lost: 0,
                    is_detached: false,
                    monster: None,
                    has_minion_power: false,
                    powers: Vec::new(),
                },
                CreatureInst {
                    handle: ec,
                    combat_id: Some(1),
                    side: CombatSide::Enemy,
                    slot_name: Some(std::borrow::Cow::Borrowed("slot_0")),
                    is_player: false,
                    pet_owner_player_index: None,
                    monster_id: Some(MonsterId::FuzzyWurmCrawler),
                    current_hp: enemy_hp,
                    max_hp: enemy_hp,
                    block: 0,
                    cumulative_hp_lost: 0,
                    is_detached: false,
                    monster: Some(Box::new(MonsterInst {
                        monster_id: MonsterId::FuzzyWurmCrawler,
                        rng: Rng::from_seed(77),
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
                },
            ],
            power_extensions: Vec::new(),
            ally_handles: vec![pc],
            enemy_handles: vec![ec],
            escaped_handles: smallvec::SmallVec::new(),
            removed_handles: smallvec::SmallVec::new(),
            spawned_enemy_handles: smallvec::smallvec![ec],
            pet_handles: smallvec::SmallVec::new(),
            attacking_creatures: smallvec::SmallVec::new(),
            deferred_death_cleanup: smallvec::SmallVec::new(),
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
        export_live_state(&state).unwrap()
    }

    #[test]
    fn host_v1_overall_timeout_returns_timed_out_and_potion_unsatisfied_returns_failed() {
        use sts2_types::{CardId, RoomType};

        let growth = serde_json::json!({
            "handOfGreed": 0, "theHunt": 0, "feed": 0, "royalties": 0,
            "alchemize": 0, "geneticAlgorithm": 0, "theScythe": 0,
            "goopy": 0, "forbiddenGrimoire": 0, "madScience": 0, "showOff": 0,
            "thirdParty": null
        });

        // 1. overallTimeoutMilliseconds = 1 on multi-turn search returns TimedOut + overall_timeout.
        let timeout_deck = [
            CardId::Armaments,
            CardId::Bash,
            CardId::StrikeIronclad,
            CardId::StrikeIronclad,
            CardId::DefendIronclad,
            CardId::DefendIronclad,
            CardId::Inflame,
            CardId::Armaments,
            CardId::StrikeIronclad,
            CardId::DefendIronclad,
            CardId::Bash,
            CardId::StrikeIronclad,
            CardId::DefendIronclad,
            CardId::StrikeIronclad,
            CardId::DefendIronclad,
        ];
        let timeout_live =
            build_host_test_live_json(&timeout_deck, 9999, [None, None, None], true, 0, RoomType::Monster);
        let timeout_req = serde_json::json!({
            "abiVersion": 1,
            "requestId": "v1-timeout-test",
            "liveState": timeout_live,
            "characterId": "IRONCLAD",
            "ascension": 0,
            "gameMode": "Standard",
            "encounterIsWeak": true,
            "initialEncounterMonsterCount": 1,
            "totalFloor": 1,
            "actIndex": 0,
            "mapCol": 0,
            "mapRow": 0,
            "priorBattleHpLost": 0,
            "searchBudgetMilliseconds": 10000,
            "overallTimeoutMilliseconds": 1,
            "maxDegreeOfParallelism": 1,
            "policy": {
                "potionPolicy": "Disabled",
                "potionDirectives": [],
                "predictPotionReward": false,
                "relicStrategyEnabled": true,
                "relicCounterRules": [],
                "growthBudgets": growth,
                "brightestFlameMaxHpLossLimit": null,
                "ignoreLongTermRewards": false,
                "actTransitionBossHpStrategy": "ProgressionFirst",
                "finalBossHpStrategy": "ProgressionFirst",
                "acceptableBattleHpLoss": 0,
                "stopAtAcceptableBattleHpLoss": true,
                "useBeamWidthPortfolio": true,
                "useNoveltyPortfolio": false,
                "useEarlyTurnExploration": false,
                "beamWidth": 128,
                "potionFreeBeamWidth": null,
                "potionBeamWidth": null,
                "maxExpandedNodes": 500000,
                "maxCardBranchesPerNode": 64,
                "maxPileChoiceBranchesPerAction": 18,
                "maxHandChoiceBranchesPerAction": 24,
                "softTimeBudgetMilliseconds": 10000,
                "theftPolicy": "Ignore"
            }
        });
        let timeout_bytes = serde_json::to_vec(&timeout_req).unwrap();
        let cancel = AtomicBool::new(false);
        let timeout_resp = solve_in_combat_host_v1_json(&timeout_bytes, &cancel, None);
        assert_eq!(timeout_resp.outcome, "TimedOut");
        assert_eq!(timeout_resp.failure_code.as_deref(), Some("overall_timeout"));
        assert!(timeout_resp.field_path.is_none());
        assert!(timeout_resp.result.is_none());
        assert!(timeout_resp.best_so_far.is_none());

        // 2. RequireAtLeastOne & Force with potions blocked both return Failed + hard_potion_policy_unsatisfied.
        let potion_deck = [
            CardId::Bash,
            CardId::StrikeIronclad,
            CardId::StrikeIronclad,
            CardId::DefendIronclad,
            CardId::DefendIronclad,
        ];
        let blocked_potion_live = build_host_test_live_json(
            &potion_deck,
            12,
            [Some(PotionId::FirePotion), None, None],
            false,
            0,
            RoomType::Monster,
        );
        for (potion_policy, directives) in [
            ("RequireAtLeastOne", serde_json::json!([])),
            (
                "Smart",
                serde_json::json!([{ "slot": 0, "potionId": "FIRE_POTION", "directive": "Force" }]),
            ),
        ] {
            let mut req_val = timeout_req.clone();
            req_val["requestId"] = serde_json::json!("v1-potion-unsat");
            req_val["liveState"] = serde_json::to_value(&blocked_potion_live).unwrap();
            req_val["overallTimeoutMilliseconds"] = serde_json::json!(5000);
            req_val["policy"]["potionPolicy"] = serde_json::json!(potion_policy);
            req_val["policy"]["potionDirectives"] = directives;
            req_val["policy"]["beamWidth"] = serde_json::json!(16);
            req_val["policy"]["maxExpandedNodes"] = serde_json::json!(500);
            req_val["policy"]["softTimeBudgetMilliseconds"] = serde_json::json!(2000);

            let bytes = serde_json::to_vec(&req_val).unwrap();
            let resp = solve_in_combat_host_v1_json(&bytes, &cancel, None);
            assert_eq!(resp.outcome, "Failed");
            assert_eq!(
                resp.failure_code.as_deref(),
                Some("hard_potion_policy_unsatisfied")
            );
            assert_eq!(resp.field_path.as_deref(), Some("policy.potionPolicy"));
            assert!(resp.result.is_none());
            assert!(resp.best_so_far.is_none());
        }
    }

    #[test]
    fn host_v1_post_search_cancellation_returns_cancelled_with_best_so_far() {
        use sts2_types::{CardId, RoomType};

        let growth = serde_json::json!({
            "handOfGreed": 0, "theHunt": 0, "feed": 0, "royalties": 0,
            "alchemize": 0, "geneticAlgorithm": 0, "theScythe": 0,
            "goopy": 0, "forbiddenGrimoire": 0, "madScience": 0, "showOff": 0,
            "thirdParty": null
        });
        let live = build_host_test_live_json(
            &[
                CardId::StrikeIronclad,
                CardId::StrikeIronclad,
                CardId::StrikeIronclad,
                CardId::DefendIronclad,
                CardId::DefendIronclad,
            ],
            6,
            [None, None, None],
            true,
            0,
            RoomType::Monster,
        );
        let req_val = serde_json::json!({
            "abiVersion": 1,
            "requestId": "v1-post-search-cancel-test",
            "liveState": live,
            "characterId": "IRONCLAD",
            "ascension": 0,
            "gameMode": "Standard",
            "encounterIsWeak": true,
            "initialEncounterMonsterCount": 1,
            "totalFloor": 1,
            "actIndex": 0,
            "mapCol": 0,
            "mapRow": 0,
            "priorBattleHpLost": 0,
            "searchBudgetMilliseconds": 2000,
            "overallTimeoutMilliseconds": 5000,
            "maxDegreeOfParallelism": 1,
            "policy": {
                "potionPolicy": "Disabled",
                "potionDirectives": [],
                "predictPotionReward": false,
                "relicStrategyEnabled": true,
                "relicCounterRules": [],
                "growthBudgets": growth,
                "brightestFlameMaxHpLossLimit": null,
                "ignoreLongTermRewards": false,
                "actTransitionBossHpStrategy": "ProgressionFirst",
                "finalBossHpStrategy": "ProgressionFirst",
                "acceptableBattleHpLoss": 0,
                "stopAtAcceptableBattleHpLoss": true,
                "useBeamWidthPortfolio": false,
                "useNoveltyPortfolio": false,
                "useEarlyTurnExploration": false,
                "beamWidth": 16,
                "potionFreeBeamWidth": null,
                "potionBeamWidth": null,
                "maxExpandedNodes": 500,
                "maxCardBranchesPerNode": 32,
                "maxPileChoiceBranchesPerAction": 18,
                "maxHandChoiceBranchesPerAction": 24,
                "softTimeBudgetMilliseconds": 2000,
                "theftPolicy": "Ignore"
            },
        });
        let req_bytes = serde_json::to_vec(&req_val).unwrap();
        let cancel = AtomicBool::new(false);
        let resp = solve_in_combat_host_v1_json_with_hook(&req_bytes, &cancel, None, || {
            cancel.store(true, Ordering::Relaxed);
        });
        assert_eq!(resp.outcome, "Cancelled");
        assert!(resp.result.is_none());
        let best = resp
            .best_so_far
            .expect("verified route should be preserved as bestSoFar when cancelled during replay");
        assert!(!best.actions.is_empty());
        assert!(best.terminal.all_enemies_dead);
    }
}
