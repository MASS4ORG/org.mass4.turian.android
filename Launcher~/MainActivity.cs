using System.Runtime.InteropServices;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Views.InputMethods;
using Android.Views;
using Android.Widget;
using Android.Window;
using Microsoft.Extensions.Logging;
using EngineApplication = Turian.Engine.Core.Application;
using ICharSequence = Java.Lang.ICharSequence;

namespace Turian.Android;

/// <summary>Owns the Android view and forwards lifecycle changes to the engine's game thread.</summary>
[Activity(MainLauncher = true, Exported = true, Theme = "@android:style/Theme.Material.NoActionBar",
    ScreenOrientation = ScreenOrientation.FullUser,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
public class MainActivity : Activity, ISurfaceHolderCallback
{
#if DEBUG || DEVELOPMENT_BUILD
    const bool Development = true;
#else
    const bool Development = false;
#endif

    AndroidSurfaceHost? surface;
    readonly BufferedInputSource input = new();
    Thread? gameThread;
    BackCallback? back;
    TextInputView? textInputView;
    bool backQuits;
    volatile bool resumed;
    volatile bool hasSurface;
    volatile bool textInputRequested;
    int textInputGeneration;
    int lifecycleGeneration;

    /// <summary>Supplies the key for encrypted OAP packages before any content is opened.</summary>
    /// <returns>A 32-byte key, or null for unencrypted content.</returns>
    protected virtual byte[]? GetContentKey() => null;

    /// <inheritdoc />
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        surface = new AndroidSurfaceHost(NativeWindow.Release);
        Window!.Attributes!.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.Always;
        var view = new SurfaceView(this);
        view.Holder!.AddCallback(this);
        view.Touch += (_, touch) =>
        {
            ForwardTouch(touch.Event!);
            touch.Handled = true;
        };
        view.SetOnApplyWindowInsetsListener(new InsetsListener(ForwardInsets));
        var root = new FrameLayout(this);
        root.AddView(view, new FrameLayout.LayoutParams(-1, -1));
        textInputView = new TextInputView(this, AcceptCommittedText, ForwardTextKey);
        textInputView.Focusable = true;
        textInputView.FocusableInTouchMode = true;
        textInputView.Alpha = 0;
        textInputView.Visibility = ViewStates.Invisible;
        textInputView.ImportantForAccessibility = ImportantForAccessibility.No;
        root.AddView(textInputView, new FrameLayout.LayoutParams(1, 1));
        SetContentView(root);
        input.TextInputActivityChanged = active =>
        {
            var lifecycle = Volatile.Read(ref lifecycleGeneration);
            RunOnUiThread(() =>
            {
                if (lifecycle == Volatile.Read(ref lifecycleGeneration))
                {
                    SetTextInputActive(active);
                }
            });
        };
        back = new BackCallback(() => surface.Post(() =>
        {
            if (backQuits)
            {
                EngineApplication.Quit();
            }
            else
            {
                input.PushKeyDown(Silk.NET.Input.Key.Escape);
                input.PushKeyUp(Silk.NET.Input.Key.Escape);
            }
        }));
        OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(0, back);
        gameThread = new Thread(RunPlayer) { IsBackground = true, Name = "Turian game" };
        gameThread.Start();
    }

    /// <inheritdoc />
    protected override void OnResume()
    {
        base.OnResume();
        resumed = true;
        Window!.InsetsController?.Hide(WindowInsets.Type.SystemBars());
        if (Window.InsetsController is { } controller)
        {
            controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
        }
        surface?.SetPaused(false);
        UpdateTextInputVisibility();
    }

    /// <inheritdoc />
    protected override void OnPause()
    {
        resumed = false;
        Interlocked.Increment(ref lifecycleGeneration);
        DeactivateTextInput();
        surface?.Post(input.Clear);
        surface?.SetPaused(true);
        base.OnPause();
    }

    /// <inheritdoc />
    protected override void OnDestroy()
    {
        DeactivateTextInput();
        input.TextInputActivityChanged = null;
        if (back is not null)
        {
            OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(back);
        }
        surface?.Close();
        gameThread?.Join(AndroidSurfaceHost.DefaultDetachTimeout);
        back?.Dispose();
        base.OnDestroy();
    }

    /// <inheritdoc />
    public void SurfaceCreated(ISurfaceHolder holder)
    {
        hasSurface = true;
        var native = NativeWindow.FromSurface(JNIEnv.Handle, holder.Surface!.Handle);
        var frame = holder.SurfaceFrame!;
        surface!.Attach(native, new Int2(frame.Width(), frame.Height()));
        UpdateTextInputVisibility();
    }

    /// <inheritdoc />
    public void SurfaceChanged(ISurfaceHolder holder, global::Android.Graphics.Format format, int width, int height) =>
        surface?.Resize(new Int2(width, height));

    /// <inheritdoc />
    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        hasSurface = false;
        Interlocked.Increment(ref lifecycleGeneration);
        DeactivateTextInput();
        surface?.Detach();
    }

    void SetTextInputActive(bool active)
    {
        if (active && (!resumed || !hasSurface || IsFinishing || IsDestroyed))
        {
            return;
        }
        textInputRequested = active;
        if (active)
        {
            UpdateTextInputVisibility();
        }
        else
        {
            DeactivateTextInput();
        }
    }

    void UpdateTextInputVisibility()
    {
        if (!textInputRequested || !resumed || !hasSurface || textInputView is null || IsFinishing || IsDestroyed)
        {
            return;
        }
        var generation = Interlocked.Increment(ref textInputGeneration);
        textInputView.SetInputGeneration(generation);
        textInputView.Visibility = ViewStates.Visible;
        textInputView.RequestFocus();
        textInputView.Post(() =>
        {
            if (generation == Volatile.Read(ref textInputGeneration) && textInputRequested && resumed && hasSurface)
            {
                (GetSystemService(InputMethodService) as InputMethodManager)?.ShowSoftInput(textInputView,
                    ShowFlags.Implicit);
            }
        });
    }

    void DeactivateTextInput()
    {
        Interlocked.Increment(ref textInputGeneration);
        if (textInputView is null)
        {
            return;
        }
        textInputView.SetInputGeneration(textInputGeneration);
        (GetSystemService(InputMethodService) as InputMethodManager)?.HideSoftInputFromWindow(
            textInputView.WindowToken, HideSoftInputFlags.None);
        textInputView.ClearFocus();
        textInputView.Visibility = ViewStates.Invisible;
    }

    void AcceptCommittedText(int generation, string text)
    {
        if (generation == Volatile.Read(ref textInputGeneration) && textInputRequested && resumed && hasSurface
            && text.Length > 0)
        {
            surface?.Post(() =>
            {
                if (generation == Volatile.Read(ref textInputGeneration) && textInputRequested && resumed && hasSurface)
                {
                    input.TypeText(text);
                }
            });
        }
    }

    void ForwardTextKey(int generation, Silk.NET.Input.Key key)
    {
        if (generation == Volatile.Read(ref textInputGeneration) && textInputRequested && resumed && hasSurface)
        {
            surface?.Post(() =>
            {
                if (generation == Volatile.Read(ref textInputGeneration) && textInputRequested && resumed && hasSurface)
                {
                    input.PushKeyDown(key);
                    input.PushKeyUp(key);
                }
            });
        }
    }

    void ForwardTouch(MotionEvent motion)
    {
        var action = (int)motion.ActionMasked;
        var actionPointer = motion.GetPointerId(motion.ActionIndex);
        var pointers = new AndroidPointer[motion.PointerCount];
        for (var i = 0; i < pointers.Length; i++)
        {
            pointers[i] = new AndroidPointer(motion.GetPointerId(i), motion.GetX(i), motion.GetY(i), motion.GetPressure(i));
        }
        surface?.Post(() => AndroidTouchInput.Apply(input, action, actionPointer, pointers));
    }

    void ForwardInsets(WindowInsets insets)
    {
        var area = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
        surface?.SetInsets(new SafeAreaInsets(area.Left, area.Top, area.Right, area.Bottom));
    }

    void RunPlayer()
    {
        string? failure = null;
        var unsupportedGraphics = false;
        try
        {
            var graphics = AndroidGraphicsSupport.Probe();
            global::Android.Util.Log.Info("Turian", $"Model={(Build.Model)}; {graphics.Diagnostics}");
            if (!graphics.IsSupported)
            {
                unsupportedGraphics = true;
                throw new NotSupportedException(graphics.Diagnostics);
            }
            var level = AndroidLogProvider.LevelFor(Development);
            using var factory = LoggerFactory.Create(logging =>
                logging.SetMinimumLevel(level).AddProvider(new AndroidLogProvider(level)));
            Log.Configure(factory);
            var logger = factory.CreateLogger("Turian");
            logger.LogInformation("Starting the engine.");
            var package = PackageManager!.GetPackageInfo(PackageName!, PackageManager.PackageInfoFlags.Of(0L))!;
            var content = new ApkContentDirectory(Assets!, PackageName!, package.LongVersionCode);
            OapRuntimeKey.Set(GetContentKey());
            PrecastAssemblies.Load(content, "usercode.typeids.json", logger);
            TypeRegistry.RegisterFromManifest(content, "usercode.typeids.json", logger);
            var context = new GamePlayerContext(FilesDir!.AbsolutePath, logger,
                static services => services.BuildServiceProvider(), Development, Content: content);
            if (content.Probe("android-player.json") is not null)
            {
                backQuits = content.ReadAllText("android-player.json").Trim() == "true";
            }
            new AndroidPlayer(surface!, input).Run(context);
        }
        catch (Exception exception)
        {
            failure = exception.Message;
            global::Android.Util.Log.Error("Turian", exception.ToString());
        }
        finally
        {
            surface!.Dispose();
            OapRuntimeKey.Set(null);
            Log.Shutdown();
            RunOnUiThread(() =>
            {
                if (failure is null)
                {
                    Finish();
                    return;
                }
                if (!IsFinishing && !IsDestroyed)
                {
                    var portuguese = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pt";
                    var message = $"{Build.Model}: {failure}";
                    if (unsupportedGraphics)
                    {
                        var requirements = portuguese
                            ? "Requer Android 13, Vulkan 1.3, sincronização 2, renderização dinâmica e filtragem anisotrópica."
                            : "Requires Android 13, Vulkan 1.3, synchronization 2, dynamic rendering and anisotropic filtering.";
                        message = $"{requirements}\n{message}";
                    }
                    new AlertDialog.Builder(this).SetTitle(portuguese
                            ? "Não foi possível iniciar o Turian" : "Unable to start Turian")!
                        .SetMessage(message)!
                        .SetCancelable(false)!
                        .SetPositiveButton(global::Android.Resource.String.Ok, (_, _) => Finish())!.Show();
                }
            });
        }
    }

    sealed class InsetsListener(Action<WindowInsets> apply) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        /// <inheritdoc />
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            apply(insets);
            return insets;
        }
    }

    sealed class BackCallback(Action callback) : Java.Lang.Object, IOnBackInvokedCallback
    {
        /// <inheritdoc />
        public void OnBackInvoked() => callback();
    }

    sealed class TextInputView(Context context, Action<int, string> commit, Action<int, Silk.NET.Input.Key> key)
        : View(context)
    {
        int generation;

        public void SetInputGeneration(int value) => generation = value;

        public override bool OnCheckIsTextEditor() => true;

        public override IInputConnection? OnCreateInputConnection(EditorInfo? outAttrs)
        {
            if (outAttrs is null)
            {
                return null;
            }
            outAttrs.InputType = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions;
            outAttrs.ImeOptions = (ImeFlags)ImeAction.Done | ImeFlags.NoExtractUi | ImeFlags.NoPersonalizedLearning;
            return new TextInputConnection(this, generation, commit, key);
        }
    }

    sealed class TextInputConnection(View target, int generation, Action<int, string> commit,
        Action<int, Silk.NET.Input.Key> key) : BaseInputConnection(target, false)
    {
        string? composingText;

        public override bool CommitText(ICharSequence? text, int newCursorPosition)
        {
            composingText = null;
            if (text is not null)
            {
                commit(generation, text.ToString() ?? string.Empty);
            }
            return true;
        }

        public override bool SetComposingText(ICharSequence? text, int newCursorPosition)
        {
            composingText = text?.ToString();
            return true;
        }

        public override bool FinishComposingText()
        {
            if (composingText is { Length: > 0 } text)
            {
                commit(generation, text);
            }
            composingText = null;
            return true;
        }

        public override bool DeleteSurroundingText(int beforeLength, int afterLength)
        {
            for (var index = 0; index < beforeLength; index++)
            {
                key(generation, Silk.NET.Input.Key.Backspace);
            }
            return true;
        }

        public override bool DeleteSurroundingTextInCodePoints(int beforeLength, int afterLength) =>
            DeleteSurroundingText(beforeLength, afterLength);

        public override bool PerformEditorAction(ImeAction actionCode)
        {
            FinishComposingText();
            key(generation, Silk.NET.Input.Key.Enter);
            return true;
        }

        public override bool SendKeyEvent(KeyEvent? e)
        {
            if (e?.Action == KeyEventActions.Down)
            {
                if (e.KeyCode == Keycode.Del)
                {
                    key(generation, Silk.NET.Input.Key.Backspace);
                    return true;
                }
                if (e.KeyCode is Keycode.Enter or Keycode.NumpadEnter)
                {
                    key(generation, Silk.NET.Input.Key.Enter);
                    return true;
                }
            }
            return base.SendKeyEvent(e);
        }
    }
}

static partial class NativeWindow
{
    [LibraryImport("android", EntryPoint = "ANativeWindow_fromSurface")]
    internal static partial nint FromSurface(nint environment, nint surface);

    [LibraryImport("android", EntryPoint = "ANativeWindow_release")]
    internal static partial void Release(nint window);
}
