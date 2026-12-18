using System.Globalization;
using System.Text.Json;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Layouts;
using projectFrameCut.DraftStuff;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut;

public partial class DraftPage
{
    private const double AnnotationMarkerWidth = 14;
    private const string AnnotationMarkerClassId = "DraftPage.AnnotationMarker";

    private List<ProjectAnnotation> ReadAnnotations()
        => ProjectAnnotations.ReadJson(ProjectInfo.Properties.GetValueOrDefault(ProjectAnnotations.PropertyKey));

    private async Task SaveAnnotationsAsync(List<ProjectAnnotation> annotations)
    {
        var patch = JsonSerializer.SerializeToElement(new Dictionary<string, string>
        {
            [ProjectAnnotations.PropertyKey] = ProjectAnnotations.Serialize(annotations)
        });
        await ApplyProjectSettingsAsync(patch);
        RefreshAnnotationMarkers();
    }

    private async Task AddAnnotationAsync(uint frame, int trackId, ClipElementUI? clip)
    {
        if (IsReadonly) return;
        string? text = await DisplayPromptAsync(Localized.DraftPage_Annotation_Add, Localized.DraftPage_Annotation_Input,
            Localized._Confirm, Localized._Cancel, placeholder: Localized.DraftPage_Annotation_Input, maxLength: 2000);
        if (string.IsNullOrWhiteSpace(text)) return;

        var annotations = ReadAnnotations();
        var avoid = annotations.Select(a => a.Color)
            .Concat(Clips.Values.Select(c => c.ClipColor))
            .Append(clip?.ClipColor);
        var annotation = new ProjectAnnotation
        {
            Id = Guid.NewGuid(),
            TrackId = trackId,
            Frame = frame,
            Text = text.Trim(),
            Color = ProjectAnnotations.PickColor(avoid)
        };
        annotations.Add(annotation);
        try
        {
            await SaveAnnotationsAsync(annotations);
        }
        catch (Exception ex)
        {
            Log(ex, "Add timeline annotation", this);
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }

    private void RefreshAnnotationMarkers()
    {
        foreach (var track in Tracks.Values)
        {
            for (int i = track.Children.Count - 1; i >= 0; i--)
            {
                if (track.Children[i] is View view && view.ClassId == AnnotationMarkerClassId)
                    track.Children.RemoveAt(i);
            }
        }
        foreach (var annotation in ReadAnnotations())
        {
            if (!Tracks.TryGetValue(annotation.TrackId, out var track)) continue;
            var marker = BuildAnnotationMarker(annotation);
            double height = track.Height > 0 ? track.Height : 60;
            AbsoluteLayout.SetLayoutFlags(marker, AbsoluteLayoutFlags.None);
            AbsoluteLayout.SetLayoutBounds(marker,
                new Rect(Math.Max(0, FrameToPixel(annotation.Frame) - AnnotationMarkerWidth / 2), 0, AnnotationMarkerWidth, height));
            marker.ZIndex = 1000;
            track.Children.Add(marker);
        }
    }

    private View BuildAnnotationMarker(ProjectAnnotation annotation)
    {
        Color color;
        try { color = Color.FromArgb(annotation.Color); }
        catch { color = Colors.OrangeRed; }

        var text = annotation.Text?.Trim() ?? "";
        var badge = text.Length > 0 ? StringInfo.GetNextTextElement(text) : "!";
        var flag = new Border
        {
            BackgroundColor = color,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 4 },
            Padding = new Thickness(2, 0),
            HeightRequest = 18,
            MinimumWidthRequest = 18,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Start,
            InputTransparent = true,
            Content = new Label
            {
                Text = badge,
                FontSize = 11,
                FontAttributes = FontAttributes.Bold,
                TextColor = Colors.White,
                HorizontalTextAlignment = TextAlignment.Center,
                VerticalTextAlignment = TextAlignment.Center,
                LineBreakMode = LineBreakMode.NoWrap,
                InputTransparent = true
            }
        };
        var line = new BoxView
        {
            WidthRequest = 2,
            Color = color,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Fill,
            InputTransparent = true
        };
        var marker = new Grid
        {
            BackgroundColor = Colors.Transparent,
            ClassId = AnnotationMarkerClassId,
            WidthRequest = AnnotationMarkerWidth,
            Children = { line, flag }
        };
        ToolTipProperties.SetText(marker, annotation.Text);
        SemanticProperties.SetDescription(marker, annotation.Text);
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await ShowAnnotationPopupAsync(annotation.Id);
        marker.GestureRecognizers.Add(tap);
        return marker;
    }

    private async Task ShowAnnotationPopupAsync(Guid id)
    {
        var annotation = ReadAnnotations().FirstOrDefault(a => a.Id == id);
        if (annotation is null)
        {
            RefreshAnnotationMarkers();
            return;
        }

        var editor = new Editor
        {
            Text = annotation.Text,
            AutoSize = EditorAutoSizeOption.TextChanges,
            MinimumHeightRequest = 100
        };
        var save = new Button { Text = Localized._Save };
        var delete = new Button { Text = Localized._Remove };
        var close = new Button { Text = Localized._Cancel };
        var actions = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Star)
            },
            ColumnSpacing = 8
        };
        actions.Add(save, 0);
        actions.Add(delete, 1);
        actions.Add(close, 2);

        var content = new VerticalStackLayout
        {
            Spacing = 10,
            Padding = 4,
            Children =
            {
                new Label { Text = Localized.DraftPage_Annotation_Title, FontSize = 18, FontAttributes = FontAttributes.Bold },
                new Label
                {
                    Text = string.Format(Localized.DraftPage_Annotation_Frame, annotation.Frame),
                    FontSize = 12,
                    Opacity = 0.7
                },
                editor,
                actions
            }
        };

        close.Clicked += async (_, _) => await HidePopup(true);
        save.Clicked += async (_, _) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(editor.Text))
                {
                    await DisplayAlertAsync(Localized._Warn, Localized.DraftPage_Annotation_Empty, Localized._OK);
                    return;
                }
                var annotations = ReadAnnotations();
                var target = annotations.FirstOrDefault(a => a.Id == id);
                if (target is null)
                {
                    await HidePopup(true);
                    RefreshAnnotationMarkers();
                    return;
                }
                target.Text = editor.Text.Trim();
                await SaveAnnotationsAsync(annotations);
                await HidePopup(true);
            }
            catch (Exception ex)
            {
                Log(ex, "Save timeline annotation", this);
                await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
            }
        };
        delete.Clicked += async (_, _) =>
        {
            try
            {
                if (!await DisplayAlertAsync(Localized._Warn, Localized.DraftPage_Annotation_DeleteConfirm,
                        Localized._Remove, Localized._Cancel)) return;
                var annotations = ReadAnnotations();
                if (annotations.RemoveAll(a => a.Id == id) == 0)
                {
                    await HidePopup(true);
                    RefreshAnnotationMarkers();
                    return;
                }
                await SaveAnnotationsAsync(annotations);
                await HidePopup(true);
            }
            catch (Exception ex)
            {
                Log(ex, "Delete timeline annotation", this);
                await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
            }
        };

        await ShowAPopup(content, mode: "dialog");
    }
}
