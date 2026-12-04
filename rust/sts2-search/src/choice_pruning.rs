pub(crate) fn keeps_hand_lookahead_local(
    limit: usize,
    resolved_count: usize,
    beam_width: usize,
) -> bool {
    // 小幅超额仅需要在动作内部比较少量候选。避免短前瞻占用全局束保留名额。
    let slack = (limit / 4).min(4);
    let excess = resolved_count.saturating_sub(limit);
    excess > 0 && excess <= slack && resolved_count <= beam_width
}

#[cfg(test)]
mod tests {
    use super::keeps_hand_lookahead_local;

    #[test]
    fn only_small_overflow_uses_local_lookahead() {
        assert!(!keeps_hand_lookahead_local(24, 23, 96));
        assert!(!keeps_hand_lookahead_local(24, 24, 96));
        assert!(keeps_hand_lookahead_local(24, 25, 96));
        assert!(keeps_hand_lookahead_local(24, 28, 96));
        assert!(!keeps_hand_lookahead_local(24, 29, 96));
    }

    #[test]
    fn local_lookahead_respects_narrow_budgets() {
        assert!(!keeps_hand_lookahead_local(1, 2, 96));
        assert!(keeps_hand_lookahead_local(4, 5, 96));
        assert!(!keeps_hand_lookahead_local(4, 6, 96));
        assert!(!keeps_hand_lookahead_local(24, 28, 27));
        assert!(keeps_hand_lookahead_local(24, 28, 28));
        assert!(!keeps_hand_lookahead_local(usize::MAX, 28, 96));
    }
}
