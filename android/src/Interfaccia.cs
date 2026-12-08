using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Widget;

namespace IU4QRW.Remoto;

/// <summary>I pezzi dell'interfaccia: tutto grande (pulsanti alti almeno 56 punti) e con gli stessi colori del PC.</summary>
public static class Ui
{
    public static readonly Color Back = Color.ParseColor("#0B0E14");
    public static readonly Color Card = Color.ParseColor("#171C27");
    public static readonly Color Button_ = Color.ParseColor("#252C3A");
    public static readonly Color Accent = Color.ParseColor("#F06FB0");
    public static readonly Color Danger = Color.ParseColor("#C8323C");
    public static readonly Color Ok = Color.ParseColor("#3DD68C");
    public static readonly Color Warn = Color.ParseColor("#F5B545");
    public static readonly Color Text_ = Color.ParseColor("#EEF1F7");
    public static readonly Color Muted = Color.ParseColor("#9AA4B8");

    public static int Dp(Context context, int value) => (int)(value * context.Resources!.DisplayMetrics!.Density + 0.5f);

    private static Drawable Shape(Context context, Color color)
    {
        var shape = new GradientDrawable();
        shape.SetColor(color.ToArgb());
        shape.SetCornerRadius(Dp(context, 12));
        return new RippleDrawable(ColorStateList.ValueOf(Color.ParseColor("#55FFFFFF")), shape, null);
    }

    public static void Paint(Button button, Color color, bool dark = false)
    {
        // Ridisegnare lo sfondo solo quando cambia: si chiama di continuo.
        var key = new Java.Lang.String(color.ToArgb().ToString() + dark);
        if (button.Tag?.ToString() == key.ToString()) return;
        button.Tag = key;
        button.Background = Shape(button.Context!, color);
        button.SetTextColor(dark ? Back : Text_);
    }

    /// <summary>Scrive solo se il testo cambia: lo schermo si aggiorna più volte al secondo.</summary>
    public static void Set(TextView view, string text)
    {
        if (view.Text != text) view.Text = text;
    }

    public static Button Button(Context context, string text, Action? click = null, int height = 60, float size = 18)
    {
        var button = new Button(context) { Text = text };
        button.SetAllCaps(false);
        button.TextSize = size;
        button.SetMinimumHeight(Dp(context, height));
        button.SetMinHeight(Dp(context, height));
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        button.SetPadding(Dp(context, 6), Dp(context, 6), Dp(context, 6), Dp(context, 6));
        button.StateListAnimator = null;
        Paint(button, Button_);
        if (click != null) button.Click += (_, _) => click();
        return button;
    }

    public static TextView Label(Context context, string text, float size = 16, Color? color = null)
    {
        var label = new TextView(context) { Text = text };
        label.TextSize = size;
        label.SetTextColor(color ?? Text_);
        return label;
    }

    public static TextView Title(Context context, string text)
    {
        var label = Label(context, text.ToUpperInvariant(), 13, Muted);
        label.SetPadding(Dp(context, 4), Dp(context, 16), 0, Dp(context, 6));
        return label;
    }

    public static LinearLayout Column(Context context, int padding = 0)
    {
        var column = new LinearLayout(context) { Orientation = Orientation.Vertical };
        var p = Dp(context, padding);
        column.SetPadding(p, p, p, p);
        return column;
    }

    /// <summary>Elementi affiancati, tutti larghi uguale.</summary>
    public static LinearLayout Row(Context context, params View[] views)
    {
        // Senza l'allineamento delle righe di testo: i pulsanti restano alla stessa altezza.
        var row = new LinearLayout(context) { Orientation = Orientation.Horizontal, BaselineAligned = false };
        foreach (var view in views)
        {
            var layout = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1);
            var gap = Dp(context, 4);
            layout.SetMargins(gap, gap, gap, gap);
            row.AddView(view, layout);
        }
        return row;
    }

    /// <summary>Una griglia con tante colonne quante indicate.</summary>
    public static LinearLayout Grid(Context context, int columns, IReadOnlyList<View> views)
    {
        var grid = Column(context);
        for (var start = 0; start < views.Count; start += columns)
        {
            var line = new View[columns];
            for (var i = 0; i < columns; i++)
                line[i] = start + i < views.Count ? views[start + i] : new Space(context);
            grid.AddView(Row(context, line));
        }
        return grid;
    }

    public static EditText Field(Context context, string hint, string text = "", InputTypes type = InputTypes.ClassText)
    {
        var field = new EditText(context) { Hint = hint, Text = text, InputType = type };
        field.TextSize = 18;
        field.SetTextColor(Text_);
        field.SetHintTextColor(Muted);
        field.SetMinimumHeight(Dp(context, 56));
        field.SetSingleLine(true);
        return field;
    }

    public static EditText PasswordField(Context context)
    {
        var field = Field(context, "Password", "", InputTypes.ClassText | InputTypes.TextVariationPassword);
        // «Riga singola» toglierebbe i puntini: si rimettono dopo.
        field.TransformationMethod = Android.Text.Method.PasswordTransformationMethod.Instance;
        return field;
    }

    public static ScrollView Scroll(Context context, View content)
    {
        var scroll = new ScrollView(context) { FillViewport = true };
        scroll.AddView(content);
        return scroll;
    }

    /// <summary>Un cursore 0…100 grande, con titolo e valore. Cambia la radio quando si alza il dito.</summary>
    public static (View View, Action<int> Show) Slider(Context context, string title, Action<int> changed, bool whileMoving = false)
    {
        var column = Column(context);
        var label = Label(context, title);
        var bar = new SeekBar(context) { Max = 100 };
        bar.SetMinimumHeight(Dp(context, 48));
        bar.SetPadding(Dp(context, 16), Dp(context, 14), Dp(context, 16), Dp(context, 14));
        var touching = false;
        bar.ProgressChanged += (_, e) =>
        {
            label.Text = $"{title}: {e.Progress}";
            if (e.FromUser && whileMoving) changed(e.Progress);
        };
        bar.StartTrackingTouch += (_, _) => touching = true;
        bar.StopTrackingTouch += (_, _) =>
        {
            touching = false;
            changed(bar.Progress);
        };
        column.AddView(label);
        column.AddView(bar);
        return (column, value =>
        {
            if (!touching && bar.Progress != value) bar.Progress = value;
            Set(label, $"{title}: {bar.Progress}");
        });
    }
}
