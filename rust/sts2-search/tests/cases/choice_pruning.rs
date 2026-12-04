use super::build_combat;
use sts2_content::Sts2Content;
use sts2_search::{SearchEngine, SearchPolicy};
use sts2_types::{CardId, CharacterId, MonsterId, RelicId, RoomType};

#[test]
fn small_hand_choice_lookahead_does_not_crowd_out_the_beam() {
    let root = build_combat(
        CharacterId::Silent,
        &[
            CardId::Survivor,
            CardId::Prepared,
            CardId::DeadlyPoison,
            CardId::NoxiousFumes,
            CardId::Afterimage,
            CardId::Backflip,
            CardId::StrikeSilent,
            CardId::Dash,
            CardId::Neutralize,
            CardId::Footwork,
        ],
        &[RelicId::RingOfTheSnake],
        &[],
        &[(MonsterId::Nibbit, 40)],
        RoomType::Monster,
        "LOCAL_HAND_PROBE_4",
    );
    let policy = SearchPolicy {
        beam_width: 32,
        max_nodes: 2048,
        max_turns: 5,
        time_budget_ms: 0,
        max_degree_of_parallelism: 1,
        max_hand_choice_branches_per_action: 4,
        use_beam_width_portfolio: false,
        ..Default::default()
    };
    let single = SearchEngine
        .solve_state(&root, &policy, &Sts2Content)
        .unwrap();
    assert!(single.stats.won);
    assert_eq!(single.stats.hp_lost, 0);
    assert!(single.stats.choice_replay_attempts > 0);
    // 该场景候选拥挤时曾展开 398 个节点，给当前 366 个节点留出余量。
    assert!(single.nodes_expanded <= 380, "expanded {} nodes", single.nodes_expanded);

    let parallel = SearchEngine
        .solve_state(
            &root,
            &SearchPolicy {
                max_degree_of_parallelism: 4,
                ..policy
            },
            &Sts2Content,
        )
        .unwrap();
    assert_eq!(parallel.actions, single.actions);
    assert_eq!(parallel.nodes_expanded, single.nodes_expanded);
}
