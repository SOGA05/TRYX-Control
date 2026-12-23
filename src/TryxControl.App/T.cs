using System.Windows.Markup;
using TryxControl.Core;

namespace TryxControl.App;

/// <summary>{app:T Fr='…', En='…'} in XAML.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class T : MarkupExtension
{
    public string Fr { get; set; } = "";
    public string En { get; set; } = "";
    public override object ProvideValue(IServiceProvider services) => Lang.T(Fr, En);
}
