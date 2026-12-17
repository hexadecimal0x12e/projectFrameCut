using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using System;
using System.Collections.Generic;

namespace projectFrameCut.ApplicationPluginBase.Effect
{
    /// <summary>
    /// The App-layer UI wrapper of a Render-side <see cref="IEffectProvider"/>.
    /// It implements ONLY <see cref="IEffectProviderUIProvider"/> (plus <see cref="IBindingHostHolder"/>);
    /// it does NOT implement <see cref="IEffectProvider"/>. The wrapped provider is the exact instance being
    /// edited in the node editor, so its <see cref="IEffectProvider.Fields"/>
    /// are read and written by the property UI.
    /// </summary>
    public class EffectProviderUI : IEffectProviderUIProvider, IBindingHostHolder
    {
        public EffectProviderUI(IEffectProvider inner, IEnumerable<string>? fieldIds = null)
        {
            Inner = inner;
            this.fieldIds = fieldIds;
        }

        private readonly IEnumerable<string>? fieldIds;

        /// <summary>
        /// The underlying Render-side provider instance.
        /// </summary>
        public IEffectProvider Inner { get; }

        /// <summary>
        /// The binding host injected by the node editor, forwarded to the metadata-driven UI builder
        /// so each field can offer a bind action.
        /// </summary>
        public IEffectBindingHost? BindingHost { get; set; }
        public IReadOnlyDictionary<string, EffectArgumentFieldType>? FieldTypeOverrides { get; set; }

        /// <summary>
        /// Metadata driven property UI built from the provider's fields.
        /// </summary>
        public virtual PropertyPanelBuilder CreateUI(IEffectProvider _)
        {
            var panel = new PropertyPanelBuilder();
            EffectProviderUIHelper.BuildUI(Inner, panel, BindingHost, fieldIds, null, FieldTypeOverrides);
            return panel;
        }

        /// <summary>
        /// Handles a property panel change by writing the typed value back into the provider's parameters.
        /// </summary>
        public virtual (Dictionary<string, object>? newParams, Dictionary<string, IEffectArgumentField>? newFields) HandlePropertyPanelChange(IEffectProvider source, PropertyPanelPropertyChangedEventArgs args)
        {
            return EffectProviderUIHelper.HandleChange(Inner, args, FieldTypeOverrides);
        }

        /// <summary>
        /// Returns the static display configuration for the wrapped provider. Subclasses may override
        /// to provide custom thumbnails or field display items.
        /// </summary>
        public virtual EffectProviderDisplayItem GetDisplayItem(IEffectProvider source) => EffectProviderDisplayDefaults.BuildDefault(source);
    }
}
