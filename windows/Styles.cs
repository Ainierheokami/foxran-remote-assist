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
        const string Round = "<Setter Property='Height' Value='28'/><Setter Property='FontSize' Value='12'/><Setter Property='Padding' Value='14,0'/><Setter Property='Focusable' Value='False'/>";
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
            // 三选一里的一格：选中的那格是白底
            + @"<Style x:Key='Pick' TargetType='RadioButton'><Setter Property='FontSize' Value='12'/><Setter Property='Foreground' Value='#71717A'/><Setter Property='Cursor' Value='Hand'/>
<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RadioButton'><Border x:Name='b' Background='Transparent' CornerRadius='6' Padding='8,6' BorderThickness='1' BorderBrush='Transparent'><ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>
<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Foreground' Value='#18181B'/></Trigger>
<Trigger Property='IsChecked' Value='True'><Setter TargetName='b' Property='Background' Value='White'/><Setter TargetName='b' Property='BorderBrush' Value='#D4D4D8'/><Setter Property='Foreground' Value='#18181B'/><Setter Property='FontWeight' Value='Bold'/></Trigger>
<Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='#18181B'/></Trigger></ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter></Style>"
            // 状态条上的小按钮，深底
            + Of("Pill", "#3F3F46", "White", "#3F3F46", Round) + Of("PillStop", "#EF4444", "White", "#EF4444", Round)
            + "</ResourceDictionary>";
    }
}
