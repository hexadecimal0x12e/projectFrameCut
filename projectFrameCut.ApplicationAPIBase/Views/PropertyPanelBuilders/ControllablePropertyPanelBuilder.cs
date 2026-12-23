using Microsoft.Maui;
using Microsoft.Maui.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
#pragma warning disable CS8981 // 该类型名称仅包含小写 ascii 字符。此类名称可能会成为该语言的保留值。
using cppb = projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders.ControllablePropertyPanelBuilder;
using ppb = projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders.PropertyPanelBuilder;
using pppcea = projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders.PropertyPanelPropertyChangedEventArgs;
using acppbcta = projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders.AggregatedControllablePropertyPanelBuilderControlToken.AggregatedControllablePropertyPanelBuilderControlTokenAppender;
using Switch = Microsoft.Maui.Controls.Switch; //make code shorter
#pragma warning restore CS8981 // 该类型名称仅包含小写 ascii 字符。此类名称可能会成为该语言的保留值。

namespace projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders
{
    /// <summary>
    /// A modern edition of <see cref="PropertyPanelBuilder"/>, use token instead of id-indexed property change notification and store. 
    /// </summary>
    /// <remarks>
    /// This builder supports a uniform event-based property change notifications.
    /// </remarks>
    [System.Diagnostics.DebuggerNonUserCode()]
    public class ControllablePropertyPanelBuilder
    {
        /// <summary>
        /// Set the global default width of the <see cref="WidthOfContent"/>.
        /// </summary>
        private static double DefaultWidthOfContent => ppb.DefaultWidthOfContent;

        /// <summary>
        /// Get or set the default ratio of length of the content area (the second column) by their labels (the first column).
        /// </summary>
        /// <remarks>
        /// Use null for default value, which is equals to <see cref="DefaultWidthOfContent"/>.
        /// </remarks>
        public double? WidthOfContent { get; set; } = null;

        /// <summary>
        /// Gets or sets a value indicating whether global notifications are enabled.
        /// </summary>
        /// <remarks>
        /// When true, <see cref="AnyPropertyChanged"/> will be invoked whenever any <see cref="ControllablePropertyPanelBuilderControlToken.Updated"/> called, providing the token of the changed property.    
        /// </remarks>
        public bool EnableGlobalNotification = false;


        /// <summary>
        /// Gets or sets the default padding applied to the control's outer grid,
        /// </summary>
        public Thickness DefaultPadding { get; set; } = new Thickness(0, 8, 0, 0);

        /// <summary>
        /// Gets the tokens associated with the controllable property panel.
        /// </summary>
        public IReadOnlyList<ControllablePropertyPanelBuilderControlToken> Tokens => allTokens;

        /// <summary>
        /// Invoked when any property in the panel changes, providing the token of the changed property.
        /// Cast this to <see cref="ControllablePropertyPanelBuilderControlToken{TValueType}"/> to access the specific value type of the changed property.
        /// </summary>
        public event EventHandler<ControllablePropertyPanelPropertyChangedEventArgs>? AnyPropertyChanged;

        /// <summary>
        /// A reference to the <see cref="ControllablePropertyPanelBuilder"/> itself. 
        /// Used for keeping consistency style of <see cref="ControllablePropertyPanelBuilderControlToken.Controls"/>
        /// </summary>
        public ControllablePropertyPanelBuilder Controls => this;


        public ControllablePropertyPanelBuilder()
        {
            instanceID = Guid.NewGuid();
        }

        private Guid instanceID;
        private bool valid = true;
        private List<ControllablePropertyPanelBuilderControlToken> allTokens = new();

        /// <summary>
        /// Adds a text input box (<seealso cref="Entry"/>) with an associated label to the property panel.
        /// </summary>
        /// <param name="Id">The unique identifier for the property associated with the custom child view. Cannot be null.</param>
        /// <param name="defaultValue">The default value to assign to the property identified by <paramref name="Id"/>.</param>
        public ControllablePropertyPanelBuilderControlToken<string> AddEntry(PropertyPanelItemLabel title, string defaultValue, string placeholder, Action<Entry>? EntrySeter = null, EntryUpdateEventCallMode? mode = EntryUpdateEventCallMode.OnUnfocusedAndValueChanged)
        {
            var t = new ControllablePropertyPanelBuilderControlToken<string>(this);
            var entry = new Entry
            {
                Placeholder = placeholder,
                Text = defaultValue,
                HorizontalOptions = LayoutOptions.Fill,
                BindingContext = t
            };
            EntrySeter?.Invoke(entry);
            string lastValue = entry.Text;
            switch (mode ?? EntryUpdateEventCallMode.OnUnfocusedAndValueChanged)
            {
                case EntryUpdateEventCallMode.OnAnyTextChange:
                    entry.TextChanged += (s, e) =>
                    {
                        if (t.IsUpdatingFromToken) return;
                        lastValue = e.NewTextValue;
                        t.InvokeUpdated(e.NewTextValue, e.OldTextValue);
                    };
                    break;
                case EntryUpdateEventCallMode.OnUnfocused:
                    entry.Unfocused += (s, e) =>
                    {
                        if (t.IsUpdatingFromToken) return;
                        var oldValue = lastValue;
                        lastValue = entry.Text;
                        t.InvokeUpdated(entry.Text, oldValue);
                    };
                    break;
                case EntryUpdateEventCallMode.OnUnfocusedAndValueChanged:
                    entry.Focused += (_, _) =>
                    {
                        lastValue = entry.Text;
                    };
                    entry.Unfocused += (s, e) =>
                    {
                        if (!t.IsUpdatingFromToken && entry.Text != lastValue)
                        {
                            var oldValue = lastValue;
                            lastValue = entry.Text;
                            t.InvokeUpdated(entry.Text, oldValue);
                        }
                    };
                    break;
            }
            Register(t, entry, title, () => entry.Text, value =>
            {
                entry.Text = value;
                lastValue = entry.Text;
            });
            return t;
        }


        public ControllablePropertyPanelBuilderControlToken AddText(PropertyPanelItemLabel label)
            => AddCustomChild(label.LabelConfigure());

        public ControllablePropertyPanelBuilderControlToken<string> AddText(string content, double fontSize = 14, FontAttributes fontAttributes = FontAttributes.None, Action<Label>? LabelSetter = null)
        {
            var token = new ControllablePropertyPanelBuilderControlToken<string>(this);
            var label = new Label
            {
                Text = content,
                FontSize = fontSize,
                FontAttributes = fontAttributes
            };
            LabelSetter?.Invoke(label);
            Register(token, label, null, () => label.Text, value => label.Text = value);
            return token;
        }

        public ControllablePropertyPanelBuilderControlToken<string> AddTwoPaneText(PropertyPanelItemLabel header, PropertyPanelItemLabel label)
        {
            var token = new ControllablePropertyPanelBuilderControlToken<string>(this);
            Register(token, label.LabelConfigure(), header, label.GetText, label.SetText);
            return token;
        }

        public ControllablePropertyPanelBuilderControlToken<bool> AddCheckbox(PropertyPanelItemLabel title, bool defaultValue, Action<CheckBox>? CheckboxSetter = null, Action<Label>? LabelSetter = null)
        {
            var controlToken = new ControllablePropertyPanelBuilderControlToken<bool>(this);
            var checkbox = new CheckBox
            {
                IsChecked = defaultValue,
                HorizontalOptions = LayoutOptions.End,
                BindingContext = controlToken
            };
            CheckboxSetter?.Invoke(checkbox);
            var lastValue = checkbox.IsChecked;
            checkbox.CheckedChanged += (_, e) =>
            {
                if (controlToken.IsUpdatingFromToken) return;
                var oldValue = lastValue;
                lastValue = e.Value;
                controlToken.InvokeUpdated(e.Value, oldValue);
            };
            Register(controlToken, checkbox, title, () => checkbox.IsChecked, value =>
            {
                checkbox.IsChecked = value;
                lastValue = checkbox.IsChecked;
            });
            if (controlToken.HeaderView is Label headerLabel) LabelSetter?.Invoke(headerLabel);
            return controlToken;
        }

        [Obsolete("Use AddCheckbox instead, which is more consistent with our UI conventions.", false)]
        public ControllablePropertyPanelBuilderControlToken<bool> AddSwitch(PropertyPanelItemLabel title, bool defaultValue, Action<Switch>? SwitchSetter = null)
        {
            var controlToken = new ControllablePropertyPanelBuilderControlToken<bool>(this);
            var toggle = new Switch
            {
                IsToggled = defaultValue,
                HorizontalOptions = LayoutOptions.End,
                BindingContext = controlToken
            };
            SwitchSetter?.Invoke(toggle);
            var lastValue = toggle.IsToggled;
            toggle.Toggled += (_, e) =>
            {
                if (controlToken.IsUpdatingFromToken) return;
                var oldValue = lastValue;
                lastValue = e.Value;
                controlToken.InvokeUpdated(e.Value, oldValue);
            };
            Register(controlToken, toggle, title, () =>
            {
                lastValue = toggle.IsToggled;
                return toggle.IsToggled;
            }, value =>
            {
                toggle.IsToggled = value;
                lastValue = toggle.IsToggled;
            });
            return controlToken;
        }

        public ControllablePropertyPanelBuilderControlToken<string?> AddPicker(PropertyPanelItemLabel title, string[] values, string? defaultOne = null, Action<Picker>? PickerSetter = null)
        {
            var controlToken = new ControllablePropertyPanelBuilderControlToken<string?>(this);
            var picker = new Picker
            {
                ItemsSource = values,
                SelectedIndex = Array.IndexOf(values, defaultOne),
                BindingContext = controlToken
            };
            PickerSetter?.Invoke(picker);
            var lastValue = picker.SelectedItem as string;
            void NotifySelectionChanged()
            {
                if (controlToken.IsUpdatingFromToken) return;
                var selected = picker.SelectedItem as string;
                if (selected is null || selected == lastValue) return;
                var oldValue = lastValue;
                lastValue = selected;
                controlToken.InvokeUpdated(selected, oldValue);
            }
#if !iDevices
            picker.SelectedIndexChanged += (_, _) => NotifySelectionChanged();
#else
            picker.Closed += (_, _) => NotifySelectionChanged();
#endif
            Register(controlToken, picker, title, () => picker.SelectedItem as string, value =>
            {
                picker.SelectedIndex = value is null ? -1 : Array.IndexOf(values, value);
                lastValue = picker.SelectedItem as string;
            });
            return controlToken;
        }

        public ControllablePropertyPanelBuilderControlToken<double> AddSlider(PropertyPanelItemLabel title, double min, double max, double defaultValue, Action<Slider>? SliderSetter = null, SliderUpdateEventCallMode? eventCallMode = SliderUpdateEventCallMode.OnMouseUp)
        {
            var controlToken = new ControllablePropertyPanelBuilderControlToken<double>(this);
            var slider = new Slider
            {
                Minimum = min,
                Maximum = max,
                Value = defaultValue,
                HorizontalOptions = LayoutOptions.Fill,
                BindingContext = controlToken
            };
            SliderSetter?.Invoke(slider);
            var lastValue = slider.Value;
            void NotifyValueChanged(double value)
            {
                if (controlToken.IsUpdatingFromToken || value == lastValue) return;
                var oldValue = lastValue;
                lastValue = value;
                controlToken.InvokeUpdated(value, oldValue);
            }
            if ((eventCallMode ?? SliderUpdateEventCallMode.OnMouseUp) == SliderUpdateEventCallMode.OnValueChanged)
            {
                slider.ValueChanged += (_, e) => NotifyValueChanged(e.NewValue);
            }
            else
            {
                slider.DragCompleted += (_, _) => NotifyValueChanged(slider.Value);
            }
            Register(controlToken, slider, title, () => slider.Value, value =>
            {
                slider.Value = value;
                lastValue = slider.Value;
            });
            return controlToken;
        }

        public ControllablePropertyPanelBuilderControlToken<(double X, double Y, double W, double H)> AddPositionTupleInputBox(
            PropertyPanelItemLabel title,
            PositionTupleMode mode,
            (double X, double Y, double W, double H) defaultValue,
            Action<Entry>? EntrySetter = null,
            double entryWidth = 60,
            EntryUpdateEventCallMode? eventCallMode = EntryUpdateEventCallMode.OnUnfocused)
        {
            var token = new ControllablePropertyPanelBuilderControlToken<(double X, double Y, double W, double H)>(this);
            var currentValue = defaultValue;
            Register(token, new SingleLineLabel("WIP").LabelConfigure(), title, () => currentValue, value => currentValue = value);
            return token;
        }

        public ControllablePropertyPanelBuilderControlToken AddSeparator(Action<BoxView>? BoxViewSetter = null)
        {
            var separator = new BoxView
            {
                HeightRequest = 1,
                BackgroundColor = Colors.Gray,
                HorizontalOptions = LayoutOptions.Fill
            };
            BoxViewSetter?.Invoke(separator);
            var token = new ControllablePropertyPanelBuilderControlToken(this, separator, null, separator);
            allTokens.Add(token);
            return token;
        }

        public ControllablePropertyPanelBuilderControlToken<bool> AddCollapsibleSection(string headerText, Action<ControllablePropertyPanelBuilder> contentBuilder, bool defaultExpanded = false, Thickness? contentPadding = null)
        {
            var token = new ControllablePropertyPanelBuilderControlToken<bool>(this);
            var chevron = new Label
            {
                Text = defaultExpanded ? "▼" : "▶",
                FontSize = 11,
                VerticalTextAlignment = TextAlignment.Center,
                VerticalOptions = LayoutOptions.Center
            };
            var headerLabel = new Label
            {
                Text = headerText,
                FontSize = 13,
                FontAttributes = FontAttributes.Bold,
                VerticalOptions = LayoutOptions.Center
            };
            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star)
                },
                ColumnSpacing = 6,
                Padding = new Thickness(0, 4)
            };
            headerGrid.Add(chevron);
            headerGrid.Add(headerLabel, 1, 0);

            var nestedBuilder = new ControllablePropertyPanelBuilder
            {
                EnableGlobalNotification = EnableGlobalNotification,
                WidthOfContent = WidthOfContent,
                DefaultPadding = DefaultPadding
            };
            contentBuilder(nestedBuilder);
            var contentLayout = nestedBuilder.Build();
            contentLayout.IsVisible = defaultExpanded;
            contentLayout.Padding = contentPadding ?? new Thickness(12, 0, 0, 0);
            nestedBuilder.AnyPropertyChanged += (_, e) => AnyPropertyChanged?.Invoke(this, e);

            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) =>
            {
                var oldValue = contentLayout.IsVisible;
                var newValue = !oldValue;
                contentLayout.IsVisible = newValue;
                chevron.Text = newValue ? "▼" : "▶";
                if (!token.IsUpdatingFromToken)
                {
                    token.InvokeUpdated(newValue, oldValue);
                }
            };
            headerGrid.GestureRecognizers.Add(tap);
            var wrapper = new VerticalStackLayout
            {
                Spacing = 4,
                Padding = new Thickness(0, 4, 0, 0),
                Children = { headerGrid, contentLayout }
            };
            Register(token, wrapper, null, () => contentLayout.IsVisible, expanded =>
            {
                contentLayout.IsVisible = expanded;
                chevron.Text = expanded ? "▼" : "▶";
            });
            return token;
        }

        public ControllablePropertyPanelBuilderControlToken<object?> AddButton(string buttonText, Action<Button>? ButtonSetter = null)
        {
            var controlToken = new ControllablePropertyPanelBuilderControlToken<object?>(this);
            var button = new Button
            {
                Text = buttonText,
                HorizontalOptions = LayoutOptions.Fill,
                BindingContext = controlToken
            };
            ButtonSetter?.Invoke(button);
            button.Clicked += (_, _) => controlToken.InvokeUpdated(null, null);
            Register(controlToken, button, null, () => null, _ => { });
            return controlToken;
        }

        public ControllablePropertyPanelBuilderControlToken<object?> AddIconTitleDescriptionCard(
            ImageSource icon,
            string title,
            string description,
            object? defaultValue = null,
            object? tappedValue = null,
            bool invokeOnTap = true,
            Action<Border>? CardSetter = null,
            Action<Border>? IconContainerSetter = null,
            Action<Image>? IconSetter = null,
            Action<Label>? TitleSetter = null,
            Action<Label>? DescriptionSetter = null)
        {
            var controlToken = new ControllablePropertyPanelBuilderControlToken<object?>(this);
            var iconImage = new Image
            {
                Source = icon,
                Aspect = Aspect.AspectFit,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            };
            IconSetter?.Invoke(iconImage);
            var iconContainer = new Border
            {
                Content = iconImage,
                Padding = new Thickness(8),
                HorizontalOptions = LayoutOptions.Start,
                VerticalOptions = LayoutOptions.Center
            };
            IconContainerSetter?.Invoke(iconContainer);
            var titleLabel = new Label
            {
                Text = title,
                FontAttributes = FontAttributes.Bold,
                VerticalOptions = LayoutOptions.Center
            };
            TitleSetter?.Invoke(titleLabel);
            var descriptionLabel = new Label
            {
                Text = description,
                FontSize = 12,
                VerticalOptions = LayoutOptions.Center
            };
            DescriptionSetter?.Invoke(descriptionLabel);
            var textStack = new VerticalStackLayout
            {
                Spacing = 2,
                VerticalOptions = LayoutOptions.Center,
                Children = { titleLabel, descriptionLabel }
            };
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = GridLength.Star }
                },
                ColumnSpacing = 12,
                RowDefinitions = new RowDefinitionCollection
                {
                    new RowDefinition { Height = GridLength.Auto }
                }
            };
            grid.Add(iconContainer);
            grid.Add(textStack, 1, 0);
            var card = new Border
            {
                Content = grid,
                Padding = new Thickness(12),
                Margin = DefaultPadding
            };
            CardSetter?.Invoke(card);
            var currentValue = defaultValue;
            if (invokeOnTap)
            {
                var tapped = tappedValue ?? defaultValue ?? new object();
                var gesture = new TapGestureRecognizer();
                gesture.Tapped += (_, _) =>
                {
                    var oldValue = currentValue;
                    currentValue = tapped;
                    controlToken.InvokeUpdated(currentValue, oldValue);
                };
                card.GestureRecognizers.Add(gesture);
            }
            Register(controlToken, card, null, () => currentValue, value => currentValue = value);
            return controlToken;
        }

        /// <summary>
        /// Adds a custom child view to the property panel and associates it with a property, with an optional header label.
        /// </summary>
        /// <remarks>
        /// Use this method to add a custom child view to the property panel, where the child view is created using the provided <paramref name="viewFactory"/> function. The <paramref name="valueProvider"/> function is used to retrieve the current value of the property, and the <paramref name="updateAction"/> function is used to update the property value when it changes.
        /// <para />
        /// <code>
        /// cppb.AddChildFromBuilder(
        ///     "Title",
        ///     token =>
        ///     {
        ///         var entry = new Entry();
        ///         entry.TextChanged += (_, e) => token.InvokeUpdated(e.NewTextValue, e.OldTextValue);
        ///         return entry;
        ///     },
        ///     view => view.Text,
        ///     (view, value) => view.Text = value,
        ///     "default value"
        /// ).Assign(out var token);
        /// </code>
        /// </remarks>
        /// <typeparam name="TValueType">Type of the value associated with the custom child view</typeparam>
        /// <typeparam name="TValueContainerViewType">Type of the view that contains the value</typeparam>
        /// <param name="title">The title of the property</param>
        /// <param name="viewFactory">A function that creates the custom child view</param>
        /// <param name="valueProvider">A function that retrieves the current value of the property</param>
        /// <param name="updateAction">A function that updates the property value when it changes</param>
        /// <param name="defaultValue">The default value of the property</param>
        /// <returns>The control token for the created child view.</returns>
        public ControllablePropertyPanelBuilderControlToken<TValueType> AddChildFromBuilder<TValueContainerViewType, TValueType>(PropertyPanelItemLabel? title, Func<ControllablePropertyPanelBuilderControlToken<TValueType>, TValueContainerViewType> viewFactory, Func<TValueContainerViewType, TValueType> valueProvider, Action<TValueContainerViewType, TValueType> updateAction, TValueType? defaultValue = default) where TValueContainerViewType : View
        {
            var token = new ControllablePropertyPanelBuilderControlToken<TValueType>(this);
            var view = viewFactory(token);
            if (defaultValue is not null) updateAction(view, defaultValue);
            Register(token, view, title, () => valueProvider(view), d => updateAction(view, d));
            return token;
        }

        /// <summary>
        /// Adds a custom child view to the property panel and associates it with a property without a header label.
        /// </summary>
        /// <remarks>
        /// Use this method to add a custom child view to the property panel, where the child view is created using the provided <paramref name="viewFactory"/> function. The <paramref name="valueProvider"/> function is used to retrieve the current value of the property, and the <paramref name="updateAction"/> function is used to update the property value when it changes.
        /// <para />
        /// <code>
        /// cppb.AddChildFromBuilder(
        ///     token =>
        ///     {
        ///         var entry = new Entry();
        ///         entry.TextChanged += (_, e) => token.InvokeUpdated(e.NewTextValue, e.OldTextValue);
        ///         return entry;
        ///     },
        ///     view => view.Text,
        ///     (view, value) => view.Text = value,
        ///     "default value"
        /// ).Assign(out var token);
        /// </code>
        /// </remarks>
        /// <typeparam name="TValueType">Type of the value associated with the custom child view</typeparam>
        /// <typeparam name="TValueContainerViewType">Type of the view that contains the value</typeparam>
        /// <param name="viewFactory">A function that creates the custom child view</param>
        /// <param name="valueProvider">A function that retrieves the current value of the property</param>
        /// <param name="updateAction">A function that updates the property value when it changes</param>
        /// <param name="defaultValue">The default value of the property</param>
        /// <returns>The control token for the created child view.</returns>
        public ControllablePropertyPanelBuilderControlToken<TValueType> AddChildFromBuilder<TValueContainerViewType, TValueType>(Func<ControllablePropertyPanelBuilderControlToken<TValueType>, TValueContainerViewType> viewFactory, Func<TValueContainerViewType, TValueType> valueProvider, Action<TValueContainerViewType, TValueType> updateAction, TValueType? defaultValue = default) where TValueContainerViewType : View
            => AddChildFromBuilder(null, viewFactory, valueProvider, updateAction, defaultValue);

        /// <summary>
        /// Adds a custom static child view to the property panel.
        /// </summary>
        /// <remarks>
        /// This method allows you to add a custom static child view to the property panel. The provided <paramref name="content"/> view will be added as a child with a token that can be used to control its visibility and enabled state, but without any associated property or value change notifications.
        /// </remarks>
        /// <param name="content">The view to add as a child</param>
        /// <returns>The control token for the added view.</returns>
        public ControllablePropertyPanelBuilderControlToken AddCustomChild(View content)
        {
            var token = new ControllablePropertyPanelBuilderControlToken(this, content, null, null);
            allTokens.Add(token);
            return token;
        }

        /// <summary>
        /// Adds a custom static child view with a header label to the property panel.
        /// </summary>
        /// <param name="title">The header label of the child view</param>
        /// <param name="content">The view to add as a child</param>
        /// <returns>The control token for the added view.</returns>
        public ControllablePropertyPanelBuilderControlToken AddCustomChild(PropertyPanelItemLabel title, View content)
        {
            var token = new ControllablePropertyPanelBuilderControlToken(this, content, title.LabelConfigure(), null);
            allTokens.Add(token);
            return token;
        }


        /// <summary>
        /// Appends child items conditionally.
        /// </summary>
        public ControllablePropertyPanelBuilder AppendWhen(bool condition, Action<ControllablePropertyPanelBuilder> onTrue)
        {
            if (condition)
            {
                onTrue(this);
            }
            return this;
        }

        /// <summary>
        /// Appends child items conditionally.
        /// </summary>
        public ControllablePropertyPanelBuilder AppendWhen(bool condition, Action<ControllablePropertyPanelBuilder> onTrue, Action<ControllablePropertyPanelBuilder> onFalse)
        {
            if (condition)
            {
                onTrue(this);
            }
            else
            {
                onFalse(this);
            }
            return this;
        }

        /// <summary>
        /// add the first item which condition is true, and skip the rest. If all conditions are false, do nothing.
        /// </summary>
        public ControllablePropertyPanelBuilder AppendWhen(params (Func<bool> condition, Action<ControllablePropertyPanelBuilder> onTrue)[] conditions)
        {
            foreach (var (condition, onTrue) in conditions)
            {
                if (condition())
                {
                    onTrue(this);
                    return this;
                }
            }
            return this;
        }


        /// <summary>
        /// Appends all conditionally. For each condition, if it's true, execute the corresponding onTrue action; otherwise, execute the onFalse action.
        /// </summary>
        public ControllablePropertyPanelBuilder AppendWhen(params (Func<bool> condition, Action<ControllablePropertyPanelBuilder>? onTrue, Action<ControllablePropertyPanelBuilder>? onFalse)[] conditions)
        {
            foreach (var (condition, onTrue, onFalse) in conditions)
            {
                if (condition()) onTrue?.Invoke(this);
                else onFalse?.Invoke(this);
            }
            return this;
        }

        /// <summary>
        /// Append each item in the source collection.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        public ControllablePropertyPanelBuilder Foreach<T>(IEnumerable<T> source, Action<ControllablePropertyPanelBuilder, T> appender)
        {
            foreach (var item in source)
            {
                appender(this, item);
            }
            return this;
        }

        /// <summary>
        /// Adds the tokens from another controllable property panel builder to this builder.
        /// </summary>
        /// <param name="another">The builder to merge. Builder is marked invalid after adding and tokens are not affected, <see cref="AnyPropertyChanged"/> will also be triggered when <paramref name="another"/>'s AnyPropertyChanged was triggered.</param>
        /// <returns>This builder.</returns>
        public ControllablePropertyPanelBuilder AddFromAnother(ControllablePropertyPanelBuilder another)
        {
            allTokens.AddRange(another.allTokens);
            another.AnyPropertyChanged += AnyPropertyChanged;
            another.valid = false;
            return this;
        }

        private void Register<TValueType>(ControllablePropertyPanelBuilderControlToken<TValueType> token, View content, PropertyPanelItemLabel? header, Func<TValueType> valueProvider, Action<TValueType> updateAction)
        {
            allTokens.Add(token);
            token.Setup(content, header, valueProvider, updateAction);
            if (EnableGlobalNotification) token.Updated += (s, e) => AnyPropertyChanged?.Invoke(s, e);
        }


        /// <summary>
        /// Get the final <seealso cref="VerticalStackLayout"/> of the panel created by this builder.
        /// </summary>
        public Layout Build(Layout? layout = null)
        {
            if (!valid) throw new InvalidOperationException($"This PropertyPanel is no longer valid because it has been already built or merged into another ControllablePropertyPanelBuilder instance.");
            layout ??= new VerticalStackLayout
            {
                Spacing = 10,
                Padding = new Thickness(10),
                BindingContext = this
            };
            foreach (var token in allTokens)
            {
                
                if (token.HeaderView is not null)
                {
                    var grid = new Grid
                    {
                        ColumnDefinitions = CreateTwoColumnDefinitions(),
                        RowDefinitions = new RowDefinitionCollection
                        {
                            new RowDefinition { Height = GridLength.Auto }
                        },
                        Padding = DefaultPadding
                    };
                    grid.Add(token.HeaderView);
                    grid.Add(token.View, 1, 0);
                    layout.Add(token.SetContainer(grid));
                }
                else
                {
                    layout.Add(token.SetContainer(token.View));
                }
            }
            valid = false;
            return layout;
        }


        /// <summary>
        /// Build the property panel and wrap it in a <seealso cref="ScrollView"/> for scrolling.
        /// </summary>
        /// <returns></returns>
        public ScrollView BuildWithScrollView()
        {
            var scrollView = new ScrollView
            {
                Content = Build(),
                BindingContext = this
            };
            return scrollView;
        }

        /// <summary>
        /// Build the property panel and wrap it in a <seealso cref="ScrollView"/> for scrolling, with an optional configuration action for the <seealso cref="ScrollView"/>.
        /// </summary>
        /// <param name="Configurer"></param>
        /// <returns></returns>
        public ScrollView BuildWithScrollView(Action<ScrollView>? Configure = null)
        {
            var scrollView = new ScrollView
            {
                Content = Build(),
                BindingContext = this
            };
            Configure?.Invoke(scrollView);
            return scrollView;
        }

        private ColumnDefinitionCollection CreateTwoColumnDefinitions()
        {
            double effective = WidthOfContent ?? DefaultWidthOfContent;
            var cols = new ColumnDefinitionCollection();
            if (effective >= 0)
            {
                cols.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                cols.Add(new ColumnDefinition { Width = new GridLength(effective, GridUnitType.Star) });
            }
            else
            {
                cols.Add(new ColumnDefinition { Width = new GridLength(Math.Abs(effective), GridUnitType.Star) });
                cols.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            return cols;
        }

        public override bool Equals(object? obj)
        {
            if (obj is ControllablePropertyPanelBuilder ppb) return ppb.instanceID == instanceID;
            return false;
        }

        public override int GetHashCode() => instanceID.GetHashCode();
    }
    //TODO:better xmldoc
    public class ControllablePropertyPanelBuilderControlToken
    {
        internal cppb _parent;
        internal View _itemContainer;

#pragma warning disable CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑添加 "required" 修饰符或声明为可为 null。
        public ControllablePropertyPanelBuilderControlToken(cppb parent)
#pragma warning restore CS8618  
        {
            _parent = parent;
        }

        public ControllablePropertyPanelBuilderControlToken(cppb parent, View view, View? headerView, View? itemContainer)
        {
            _parent = parent;
            View = view;
            HeaderView = headerView;
            _itemContainer = itemContainer ?? view;
        }

        /// <summary>
        /// Gets the view associated with the controllable property panel.
        /// </summary>
        public View View { get; internal set; }
        /// <summary>
        /// The view holding the title (which is in the left panel)
        /// </summary>
        public View? HeaderView { get; internal set; }

        /// <summary>
        /// Referenced to the parent <see cref="ControllablePropertyPanelBuilder"/>
        /// </summary>
        public cppb Controls { get => _parent; }

        /// <summary>
        /// Called on update.
        /// </summary>
        public event EventHandler<ControllablePropertyPanelPropertyChangedEventArgs>? Updated;

        public bool IsVisible { get => _itemContainer.IsVisible; set => _itemContainer.IsVisible = value; }

        public bool IsEnabled { get => View.IsEnabled; set => View.IsEnabled = value; }

        public ControllablePropertyPanelBuilderControlToken Assign(out ControllablePropertyPanelBuilderControlToken token)
        {
            token = this;
            return this;
        }

        /// <summary>
        /// A human-readable Id for custom usage, i.e. marking property's internal Id.
        /// </summary>
        public string? Id
        {
            get;
            set
            {
                if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Id cannot be null or whitespace.", nameof(value));
                if (!string.IsNullOrWhiteSpace(field)) throw new InvalidOperationException("Id has already been set and cannot be changed.");
                field = value;
            }
        }

        public ControllablePropertyPanelBuilderControlToken SetId(string id)
        {
            Id = id;
            return this;
        }

        public ControllablePropertyPanelBuilderControlToken SetVisible(bool isVisible)
        {
            IsVisible = isVisible;
            return this;
        }

        public ControllablePropertyPanelBuilderControlToken SetEnabled(bool isEnabled)
        {
            IsEnabled = isEnabled;
            return this;
        }

        public ControllablePropertyPanelBuilderControlToken ListenToChanges(EventHandler<ControllablePropertyPanelPropertyChangedEventArgs> handler)
        {
            Updated += handler;
            return this;
        }

        public ControllablePropertyPanelBuilderControlToken ListenToChanges(Action<ControllablePropertyPanelPropertyChangedEventArgs> handler)
        {
            Updated += (_, e) => handler(e);
            return this;
        }

        public ControllablePropertyPanelBuilderControlToken ListenToChanges(Action handler)
        {
            Updated += (_, _) => handler();
            return this;
        }

        public ControllablePropertyPanelBuilderControlToken RegisterTo(acppbcta adder)
        {
            adder.Token.Add(adder, this);
            return this;
        }

        public ControllablePropertyPanelBuilderControlToken RegisterTo(AggregatedControllablePropertyPanelBuilderControlToken aggregator, string? id = null)
        {
            aggregator.Add(this, id);
            return this;
        }

        internal View SetContainer(View container)
        {
            if (_itemContainer is not null && !ReferenceEquals(_itemContainer, container) && !_itemContainer.IsVisible)
            {
                container.IsVisible = false;
                _itemContainer.IsVisible = true;
            }
            _itemContainer = container;
            return container;
        }

        internal void InvokeUpdated(ControllablePropertyPanelPropertyChangedEventArgs e)
        {
            Updated?.Invoke(this, e);
        }

        public virtual object? GetValue() => null;

    }

    /// <summary>
    /// Forwards updates from multiple control tokens through a single event.
    /// </summary>
    public class AggregatedControllablePropertyPanelBuilderControlToken
    {
        private List<ControllablePropertyPanelBuilderControlToken> _tokens;

        public IReadOnlyList<ControllablePropertyPanelBuilderControlToken> Tokens => _tokens;

        public acppbcta RegisterAs(string id) => new(this, id);

        public AggregatedControllablePropertyPanelBuilderControlToken()
        {
            _tokens = [];
        }

        /// <summary>
        /// Invoked when any aggregated token updates. The event sender is this aggregator,
        /// and the event args identify the token that changed.
        /// </summary>
        public event EventHandler<ControllablePropertyPanelPropertyChangedEventArgs>? Updated;

        internal void Add(AggregatedControllablePropertyPanelBuilderControlTokenAppender token, ControllablePropertyPanelBuilderControlToken ct)
        {
            if (token is null) throw new ArgumentNullException(nameof(token));
            if (string.IsNullOrWhiteSpace(token.Id)) throw new ArgumentException("Token Id cannot be null or whitespace.", nameof(token));
            Add(ct, token.Id);
        }

        internal void Add(ControllablePropertyPanelBuilderControlToken ct, string? id = null)
        {
            if (ct is null) throw new ArgumentNullException(nameof(ct));
            if (id is not null)
            {
                if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Token Id cannot be null or whitespace.", nameof(id));
                if (ct.Id is null) ct.SetId(id);
                else if (ct.Id != id) throw new ArgumentException("The control token already has a different Id.", nameof(ct));
            }
            else if (string.IsNullOrWhiteSpace(ct.Id))
            {
                throw new ArgumentException("Token Id must be set before registering to an aggregator when no Id is provided.", nameof(ct));
            }
            _tokens.Add(ct);
            ct.Updated += (_, e) => Updated?.Invoke(ct, e);
        }

        public AggregatedControllablePropertyPanelBuilderControlToken ListenToChanges(EventHandler<ControllablePropertyPanelPropertyChangedEventArgs> handler)
        {
            Updated += handler;
            return this;
        }

        public AggregatedControllablePropertyPanelBuilderControlToken ListenToChanges(Action<ControllablePropertyPanelPropertyChangedEventArgs> handler)
        {
            Updated += (_, e) => handler(e);
            return this;
        }

        public AggregatedControllablePropertyPanelBuilderControlToken ListenToChanges(Action handler)
        {
            Updated += (_, _) => handler();
            return this;
        }

        public record AggregatedControllablePropertyPanelBuilderControlTokenAppender
        {
            internal AggregatedControllablePropertyPanelBuilderControlToken Token;
            public string? Id;

            internal AggregatedControllablePropertyPanelBuilderControlTokenAppender(AggregatedControllablePropertyPanelBuilderControlToken token)
            {
                Token = token;
            }
            internal AggregatedControllablePropertyPanelBuilderControlTokenAppender(AggregatedControllablePropertyPanelBuilderControlToken token, string id)
            {
                Token = token;
                Id = id;
            }
        }

    }


    public class ControllablePropertyPanelBuilderControlToken<TValueType> : ControllablePropertyPanelBuilderControlToken
    {
        Action<TValueType> _updateAction;
        Func<TValueType> _valueProvider;
        Action<string> _headerUpdateAction;
        Func<string> _headerValueProvider;

        internal bool IsUpdatingFromToken { get; private set; }

        public new event EventHandler<ControllablePropertyPanelPropertyChangedEventArgs<TValueType>>? Updated;

        internal ControllablePropertyPanelBuilderControlToken(cppb parent, View controlled, View? header, View itemContainer, Func<TValueType> valueProvider, Action<TValueType> updateAction, PropertyPanelItemLabel headerLabel) : base(parent, controlled, header, itemContainer)
        {
            _parent = parent;
            View = controlled;
            HeaderView = header;
            _valueProvider = valueProvider;
            _updateAction = updateAction;
            _headerUpdateAction = headerLabel.SetText;
            _headerValueProvider = headerLabel.GetText;
            this.Updated += (_, e) => base.InvokeUpdated(e);
        }

#pragma warning disable CS8618 // intended as Setup() will be called after construction, and token was required to notifly update before controls are ready.
        internal ControllablePropertyPanelBuilderControlToken(cppb parent) : base(parent, null!, null!, null!)
#pragma warning restore CS8618 
        {
            _parent = parent;
            this.Updated += (_, e) => base.InvokeUpdated(e);
        }

        public ControllablePropertyPanelBuilderControlToken<TValueType> Assign(out ControllablePropertyPanelBuilderControlToken<TValueType> token)
        {
            token = this;
            return this;
        }

        /// <summary>
        /// The value inside this field.
        /// </summary>
        public TValueType Value
        {
            get => _valueProvider();
            set => View.Dispatcher.Dispatch(() =>
            {
                var oldValue = _valueProvider();
                IsUpdatingFromToken = true;
                try
                {
                    _updateAction(value);
                }
                finally
                {
                    IsUpdatingFromToken = false;
                }
                InvokeUpdated(_valueProvider(), oldValue);
            });
        }

        /// <summary>
        /// The header text of this field.
        /// </summary>
        public string? Header { get => HeaderView == null ? null : _headerValueProvider(); set { ArgumentNullException.ThrowIfNull(value); if (_headerUpdateAction != null) View.Dispatcher.Dispatch(() => _headerUpdateAction(value)); } }

        public new ControllablePropertyPanelBuilderControlToken<TValueType> SetId(string id)
        {
            Id = id;
            return this;
        }

        public new ControllablePropertyPanelBuilderControlToken<TValueType> SetVisible(bool isVisible)
        {
            IsVisible = isVisible;
            return this;
        }

        public new ControllablePropertyPanelBuilderControlToken<TValueType> SetEnabled(bool isEnabled)
        {
            IsEnabled = isEnabled;
            return this;
        }

        public ControllablePropertyPanelBuilderControlToken<TValueType> ListenToChanges(EventHandler<ControllablePropertyPanelPropertyChangedEventArgs<TValueType>> handler)
        {
            Updated += handler;
            return this;
        }


        public ControllablePropertyPanelBuilderControlToken<TValueType> ListenToChanges(Action<ControllablePropertyPanelPropertyChangedEventArgs<TValueType>> handler)
        {
            Updated += (_, e) => handler(e);
            return this;
        }

        public new ControllablePropertyPanelBuilderControlToken<TValueType> ListenToChanges(Action handler)
        {
            Updated += (_, _) => handler();
            return this;
        }

        public new ControllablePropertyPanelBuilderControlToken<TValueType> RegisterTo(acppbcta adder)
        {
            adder.Token.Add(adder, this);
            return this;
        }

        public new ControllablePropertyPanelBuilderControlToken<TValueType> RegisterTo(AggregatedControllablePropertyPanelBuilderControlToken aggregator, string? id = null)
        {
            aggregator.Add(this, id);
            return this;
        }

        public void InvokeUpdated(ControllablePropertyPanelPropertyChangedEventArgs<TValueType> e)
        {
            Updated?.Invoke(this, e);
            base.InvokeUpdated(e);
        }

        public void InvokeUpdated(TValueType value, TValueType? old = default)
        {
            Updated?.Invoke(this, new(this, value, old));
        }

        internal void Setup(View content, PropertyPanelItemLabel? headerLabel, Func<TValueType> valueProvider, Action<TValueType> updateAction)
        {
            View = content;
            _itemContainer = content;
            _valueProvider = valueProvider;
            _updateAction = updateAction;
            if (headerLabel is not null)
            {
                HeaderView = headerLabel.LabelConfigure();
                _headerUpdateAction = headerLabel.SetText;
                _headerValueProvider = headerLabel.GetText;
            }
        }

        public override object? GetValue() => Value;
    }

    public class ControllablePropertyPanelBuilderCollectionControlToken<TValueType> : ControllablePropertyPanelBuilderControlToken<TValueType>
    {
        public Dictionary<string, TValueType> Data { get; private set; }

        Func<cppb, TValueType, cppb> eachOperator;

        Grid container;


#pragma warning disable CS8618 // intended as Setup() will be called after construction, and token was required to notifly update before controls are ready.
        public ControllablePropertyPanelBuilderCollectionControlToken(cppb parent, Grid containerView, Dictionary<string, TValueType> data, Func<cppb, TValueType, cppb> op) : base(parent)
#pragma warning restore CS8618

        {
            _parent = parent;
            Data = data;
            eachOperator = op;
            container = containerView;
        }

        public void Update(Dictionary<string, TValueType> newData)
        {
            Data = newData;
            Update();
        }

        public void Update()
        {
            container.Children.Clear();
            cppb child = new();
            foreach (var item in Data)
            {
                eachOperator(child, item.Value);
            }
            container.Add(child.Build());
        }
    }


    public class ControllablePropertyPanelPropertyChangedEventArgs(ControllablePropertyPanelBuilderControlToken Token) : EventArgs
    {
        public ControllablePropertyPanelBuilderControlToken Token { get; } = Token;
    }

    public class ControllablePropertyPanelPropertyChangedEventArgs<TValueType> : ControllablePropertyPanelPropertyChangedEventArgs
    {
        public new ControllablePropertyPanelBuilderControlToken<TValueType> Token { get; }
        public TValueType? NewValue { get; }
        public TValueType? OldValue { get; }

        public ControllablePropertyPanelPropertyChangedEventArgs(ControllablePropertyPanelBuilderControlToken<TValueType> Token, TValueType? Value, TValueType? OldValue = default) : base(Token)
        {
            this.Token = Token;
            this.NewValue = Value;
            this.OldValue = OldValue;
        }

        public pppcea ToLegacy() => new(Token.Id ?? "", NewValue, null);
    }



    public class ControllablePropertyPanelBuilderComparer : IEqualityComparer<ControllablePropertyPanelBuilder>
    {
        public bool Equals(ControllablePropertyPanelBuilder? x, ControllablePropertyPanelBuilder? y)
        {
            if (x is null && y is null) return true;
            if (x is null || y is null) return false;
            return x.Equals(y);
        }
        public int GetHashCode([DisallowNull] ControllablePropertyPanelBuilder obj)
        {
            return obj.GetHashCode();
        }
    }



}
