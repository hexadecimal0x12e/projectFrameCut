#if ANDROID
using Android.Content;
using Android.Views;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;

namespace projectFrameCut.Platforms.Android;

internal sealed class InteractableEditorHandler : ContentViewHandler
{
    protected override ContentViewGroup CreatePlatformView() => new AndroidViewportContentViewGroup(Context);

    protected override void ConnectHandler(ContentViewGroup platformView)
    {
        base.ConnectHandler(platformView);
        ((AndroidViewportContentViewGroup)platformView).Editor = VirtualView as InteractableEditor.IAndroidViewportGestureTarget;
    }

    protected override void DisconnectHandler(ContentViewGroup platformView)
    {
        ((AndroidViewportContentViewGroup)platformView).Editor = null;
        base.DisconnectHandler(platformView);
    }
}

internal sealed class AndroidViewportContentViewGroup : ContentViewGroup
{
    private bool _gestureActive;
    private double _startDistance;

    public AndroidViewportContentViewGroup(Context context) : base(context) { }

    public InteractableEditor.IAndroidViewportGestureTarget? Editor { get; set; }

    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e is not null && Editor is not null)
        {
            switch (e.ActionMasked)
            {
                case MotionEventActions.PointerDown when !_gestureActive && e.PointerCount >= 2:
                    _startDistance = GetDistance(e);
                    if (_startDistance > 0d)
                    {
                        _gestureActive = true;
                        Parent?.RequestDisallowInterceptTouchEvent(true);
                        Editor.BeginAndroidViewportGesture(GetFocalPoint(e));
                    }
                    break;
                case MotionEventActions.Move when _gestureActive && e.PointerCount >= 2:
                    Editor.UpdateAndroidViewportGesture(GetDistance(e) / _startDistance, GetFocalPoint(e));
                    break;
                case MotionEventActions.PointerUp:
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    if (_gestureActive)
                    {
                        _gestureActive = false;
                        Parent?.RequestDisallowInterceptTouchEvent(false);
                        Editor.EndAndroidViewportGesture();
                    }
                    break;
            }
        }

        return base.DispatchTouchEvent(e);
    }

    private Point GetFocalPoint(MotionEvent e) => new(
        Context.FromPixels((e.GetX(0) + e.GetX(1)) / 2f),
        Context.FromPixels((e.GetY(0) + e.GetY(1)) / 2f));

    private static double GetDistance(MotionEvent e)
    {
        var dx = e.GetX(0) - e.GetX(1);
        var dy = e.GetY(0) - e.GetY(1);
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
#endif
