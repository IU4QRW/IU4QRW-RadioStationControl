using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace IU4QRW.Remoto;

/// <summary>Una schermata: si costruisce una volta; si collega quando è visibile e si scollega quando non lo è.</summary>
public abstract class Screen
{
    protected Screen(MainActivity app) => App = app;

    protected MainActivity App { get; }
    public abstract View Build();
    /// <summary>È sullo schermo (anche tornando da un'altra app).</summary>
    public virtual void Shown() { }
    /// <summary>Non è più sullo schermo: qui si torna in ricezione e ci si scollega.</summary>
    public virtual void Hidden() { }
    /// <summary>Aggiornamento di ciò che si vede, più volte al secondo.</summary>
    public virtual void Tick() { }
}

[Activity(Label = "IU4QRW Remoto", MainLauncher = true, Theme = "@android:style/Theme.Material.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout |
                           ConfigChanges.SmallestScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.Keyboard,
    WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed class MainActivity : Activity
{
    private FrameLayout _root = null!;
    private Screen? _screen;
    private Handler _handler = null!;
    private Java.Lang.Runnable _tick = null!;
    private bool _visible;
    private Action<bool>? _permission;

    public SavedData Data { get; private set; } = null!;

    public void Save() => Archive.Save(this, Data);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // Sul telefono l'app resta in verticale (i tasti restano grandi); sul tablet ruota.
        if (Resources!.Configuration!.SmallestScreenWidthDp < 600) RequestedOrientation = ScreenOrientation.Portrait;
        Data = Archive.Load(this);
        _root = new FrameLayout(this);
        _root.SetBackgroundColor(Ui.Back);
        _root.SetOnApplyWindowInsetsListener(new Insets());
        SetContentView(_root);
        _handler = new Handler(Looper.MainLooper!);
        _tick = new Java.Lang.Runnable(() =>
        {
            if (!_visible) return;
            _screen?.Tick();
            _handler.PostDelayed(_tick, 150);
        });
        Show(new HomeScreen(this));
    }

    /// <summary>Lo spazio per la barra di stato, i tasti di sistema e la tastiera.</summary>
    private sealed class Insets : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var space = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.Ime() | WindowInsets.Type.DisplayCutout());
                view.SetPadding(space.Left, space.Top, space.Right, space.Bottom);
            }
#pragma warning disable CA1422
            else view.SetPadding(insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop, insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
#pragma warning restore CA1422
            return insets;
        }
    }

    public void Show(Screen screen)
    {
        if (_visible) _screen?.Hidden();
        _screen = screen;
        _root.RemoveAllViews();
        _root.AddView(screen.Build(), new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        if (_visible) screen.Shown();
    }

    public void Home() => Show(new HomeScreen(this));

    public void KeepAwake(bool on)
    {
        if (on) Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        else Window!.ClearFlags(WindowManagerFlags.KeepScreenOn);
    }

    protected override void OnStart()
    {
        base.OnStart();
        _visible = true;
        _screen?.Shown();
        _handler.Post(_tick);
    }

    protected override void OnStop()
    {
        _visible = false;
        _handler.RemoveCallbacks(_tick);
        _screen?.Hidden();
        base.OnStop();
    }

#pragma warning disable CA1422
    public override void OnBackPressed()
    {
        if (_screen is HomeScreen) base.OnBackPressed();
        else Home();
    }
#pragma warning restore CA1422

    // ---------- Dialoghi e permessi ----------

    public void Ask(string title, string message, string yes, Action confirmed)
    {
        new AlertDialog.Builder(this)
            .SetTitle(title)!.SetMessage(message)!
            .SetPositiveButton(yes, (_, _) => confirmed())!
            .SetNegativeButton("Annulla", (_, _) => { })!
            .Show();
    }

    public void Message(string text) => Toast.MakeText(this, text, ToastLength.Long)!.Show();

    public bool HasMicrophone => CheckSelfPermission(Android.Manifest.Permission.RecordAudio) == Permission.Granted;

    public void AskMicrophone(Action<bool> done)
    {
        _permission = done;
        RequestPermissions(new[] { Android.Manifest.Permission.RecordAudio }, 1);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        _permission?.Invoke(grantResults.Length > 0 && grantResults[0] == Permission.Granted);
        _permission = null;
    }
}
