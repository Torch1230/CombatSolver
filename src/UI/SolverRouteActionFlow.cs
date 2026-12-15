using Godot;

namespace CombatSolver;

// Route items wrap as units; a loop can also wrap its own actions. Keep the
// minimum width independent of the loop's preferred single-line width.
internal sealed partial class SolverRouteActionFlow : Container
{
    private const ulong OscillationWindowFrames = 4;
    private const int OscillationReversalThreshold = 2;

    private float _height;
    private ulong _lastHeightChangeFrame = ulong.MaxValue;
    private int _lastHeightDeltaSign;
    private int _directionReversals;

    public override Vector2 _GetMinimumSize()
    {
        float maxWidth = 0f;
        int childCount = GetChildCount();
        for (int index = 0; index < childCount; index++)
        {
            if (GetChild(index) is Control { Visible: true } child)
                maxWidth = Mathf.Max(maxWidth, child.GetCombinedMinimumSize().X);
        }
        return new Vector2(maxWidth, _height);
    }

    public override void _Notification(int what)
    {
        if (what == NotificationChildOrderChanged || what == NotificationVisibilityChanged)
        {
            ResetHeightOscillationState();
            return;
        }
        if (what != NotificationSortChildren) return;
        float horizontal = GetThemeConstant("h_separation");
        float vertical = GetThemeConstant("v_separation");
        float x = 0, y = 0, lineHeight = 0;
        int childCount = GetChildCount();
        for (int index = 0; index < childCount; index++)
        {
            if (GetChild(index) is not Control { Visible: true } child)
                continue;
            Vector2 minimum = child.GetCombinedMinimumSize();
            float preferredWidth;
            float layoutHeight;

            if (child is SolverLoopGroup loop)
            {
                float remainingOnLine = Size.X > 0 ? Size.X - x : float.PositiveInfinity;
                if (x > 0 && loop.NaturalWidth > remainingOnLine)
                {
                    x = 0;
                    y += lineHeight + vertical;
                    lineHeight = 0;
                }

                float availableWidth = Size.X > 0 ? Size.X - x : float.PositiveInfinity;
                Vector2 dimensions = loop.GetWrappedDimensions(availableWidth);
                preferredWidth = dimensions.X;
                layoutHeight = dimensions.Y;
            }
            else
            {
                preferredWidth = minimum.X;
                layoutHeight = minimum.Y;
            }

            float width = Mathf.Max(minimum.X, Mathf.Min(preferredWidth, Size.X > 0 ? Size.X : preferredWidth));
            if (x > 0 && Size.X > 0 && x + width > Size.X)
            {
                x = 0;
                y += lineHeight + vertical;
                lineHeight = 0;
            }
            FitChildInRect(child, new Rect2(x, y, width, layoutHeight));
            x += width + horizontal;
            lineHeight = Mathf.Max(lineHeight, layoutHeight);

            if (child is SolverLoopGroup && layoutHeight > SolverUiTokens.Size.ActionPillHeight)
            {
                x = 0;
                y += lineHeight + vertical;
                lineHeight = 0;
            }
        }
        float height = y + lineHeight;
        if (!Mathf.IsEqualApprox(_height, height))
            ApplyMeasuredHeight(height);
    }

    private void ApplyMeasuredHeight(float height)
    {
        ulong frame = Godot.Engine.GetProcessFrames();
        int deltaSign = height > _height ? 1 : -1;
        bool withinOscillationWindow = _lastHeightChangeFrame != ulong.MaxValue
            && frame >= _lastHeightChangeFrame
            && frame - _lastHeightChangeFrame <= OscillationWindowFrames;

        if (!withinOscillationWindow)
        {
            _directionReversals = 0;
        }
        else if (_lastHeightDeltaSign != 0 && deltaSign != _lastHeightDeltaSign)
        {
            _directionReversals++;
            // Converge onto the taller height when rapid width/height ping-pong occurs so
            // rows are never clipped and UpdateMinimumSize() cannot loop indefinitely.
            if (_directionReversals >= OscillationReversalThreshold && height < _height)
            {
                _lastHeightChangeFrame = frame;
                return;
            }
        }

        _height = height;
        _lastHeightDeltaSign = deltaSign;
        _lastHeightChangeFrame = frame;
        UpdateMinimumSize();
    }

    private void ResetHeightOscillationState()
    {
        _lastHeightChangeFrame = ulong.MaxValue;
        _lastHeightDeltaSign = 0;
        _directionReversals = 0;
    }
}
