namespace projectFrameCut.DraftStuff;

using projectFrameCut.Controls;
internal sealed class GuiBatchPage : DimmedModalPage
{
    private readonly Label _status = new()
    {
        Text = Localized.DraftPage_RpcProcessing,
        HorizontalTextAlignment = TextAlignment.Center,
    };
    private readonly Button _cancel = new()
    {
        Text = Localized.DraftPage_RpcBatch_Cancel,
        HorizontalOptions = LayoutOptions.Center,
    };

    public GuiBatchPage(Func<Task> cancel, string? statusOverride = null, string? cancelOverride = null)
    {
        if(statusOverride is not null) _status.Text = statusOverride;
        if (cancelOverride is not null) _cancel.Text = cancelOverride;
        Content = new Grid
        {
            Children =
            {
                CreateModalPanel(new VerticalStackLayout
                {
                    Spacing = 16,
                    Children = { new ActivityIndicator { IsRunning = true }, _status, _cancel },
                }, 640),
            },
        };
        _cancel.Clicked += async (_, _) => await cancel();
        Loaded += (_, _) => _cancel.Focus();
    }

    public void SetCancelling()
    {
        _cancel.IsEnabled = false;
        _status.Text = Localized.DraftPage_Tasks_Status_Cancelling;
    }

    public void ShowError(Exception ex)
    {
        _status.Text = Localized._ExceptionTemplate(ex);
        _cancel.IsEnabled = true;
    }

    public void DisableCancellation() => _cancel.IsEnabled = false;

    protected override bool OnBackButtonPressed() => true;
}
