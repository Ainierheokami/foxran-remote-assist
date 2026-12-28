namespace FoxranAssist
{
    static class Styles
    {
        const string Base = @"<Setter Property='Height' Value='46'/><Setter Property='FontSize' Value='15'/><Setter Property='FontWeight' Value='Bold'/><Setter Property='Cursor' Value='Hand'/><Setter Property='BorderThickness' Value='1'/>";
        const string Look = @"<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
<Border x:Name='b' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='8' Padding='{TemplateBinding Padding}'>
<ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/></Border>
<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Opacity' Value='0.88'/></Trigger>
<Trigger Property='IsEnabled' Value='False'><Setter TargetName='b' Property='Opacity' Value='0.45'/></Trigger></ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>";
        static string Of(string key, string back, string fore, string border, string more = "")
        {
            return "<Style x:Key='" + key + "' TargetType='Button'>" + Base + "<Setter Property='Background' Value='" + back + "'/><Setter Property='Foreground' Value='" + fore + "'/><Setter Property='BorderBrush' Value='" + border + "'/>" + more + Look + "</Style>";
        }

        public static readonly string Xaml = "<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>"
            + Of("Dark", "#18181B", "White", "#18181B") + Of("Light", "White", "#18181B", "#D4D4D8") + Of("Danger", "#EF4444", "White", "#EF4444")
            + Of("Plain", "Transparent", "#18181B", "Transparent")
            + Of("Small", "White", "#18181B", "#D4D4D8", "<Setter Property='Height' Value='34'/><Setter Property='FontSize' Value='13'/><Setter Property='Padding' Value='12,0'/>")
            + Of("Fold", "#FAFAFA", "#18181B", "#E4E4E7", "<Setter Property='Height' Value='42'/><Setter Property='FontWeight' Value='Normal'/><Setter Property='Padding' Value='12,0'/><Setter Property='HorizontalContentAlignment' Value='Stretch'/>")
            + Of("Row", "Transparent", "#18181B", "Transparent", "<Setter Property='FontWeight' Value='Normal'/><Setter Property='HorizontalContentAlignment' Value='Stretch'/>")
            + Of("Link", "Transparent", "#18181B", "Transparent", "<Setter Property='Height' Value='Auto'/><Setter Property='FontSize' Value='12'/><Setter Property='FontWeight' Value='Normal'/><Setter Property='Padding' Value='8,0'/>")
            + "<Style x:Key='Field' TargetType='TextBox'><Setter Property='Height' Value='38'/><Setter Property='Padding' Value='8,0'/><Setter Property='VerticalContentAlignment' Value='Center'/><Setter Property='BorderBrush' Value='#D4D4D8'/><Setter Property='FontSize' Value='14'/></Style>"
            + "</ResourceDictionary>";
    }
}
