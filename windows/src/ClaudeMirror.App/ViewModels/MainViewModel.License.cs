using ClaudeMirror.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClaudeMirror.App.ViewModels;

/// <summary>Free vs Pro: the License card in Settings, and what the window locks without a key.</summary>
public partial class MainViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFree), nameof(EffectiveColorTheme))]
    public partial bool IsPro { get; private set; }
    public bool IsFree => !IsPro;
    [ObservableProperty] public partial string LicenseSummary { get; private set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLicenseError))] public partial string LicenseError { get; private set; } = "";
    public bool HasLicenseError => LicenseError.Length > 0;
    [ObservableProperty] public partial bool IsLicenseBusy { get; private set; }
    [ObservableProperty] public partial string LicenseKeyInput { get; set; } = "";

    /// <summary>The color theme on screen: the saved choice with Pro, the Windows default without.</summary>
    public AppColorTheme EffectiveColorTheme => IsPro ? ColorTheme : AppColorTheme.Default;

    private void SyncLicense()
    {
        IsPro = _engine.Licensing.IsPro();
        var state = _engine.Licensing.State;
        LicenseSummary = IsPro
            ? $"Pro is active on this PC{(state?.CustomerEmail is { } email ? $" for {email}" : "")}."
            : "You're on the free version. Pro unlocks Insights, personalized tips and color themes.";
    }

    /// <summary>A weekly check with Lemon Squeezy; offline it changes nothing.</summary>
    private async Task RevalidateLicenseAsync()
    {
        await _engine.Licensing.RevalidateIfDueAsync();
        SyncLicense();
    }

    [RelayCommand]
    private async Task ActivateLicenseAsync()
    {
        IsLicenseBusy = true;
        LicenseError = "";
        try
        {
            var error = await _engine.Licensing.ActivateAsync(LicenseKeyInput);
            if (error is null) LicenseKeyInput = "";
            LicenseError = error ?? "";
            SyncLicense();
        }
        finally
        {
            IsLicenseBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeactivateLicenseAsync()
    {
        IsLicenseBusy = true;
        try
        {
            await _engine.Licensing.DeactivateAsync();
            LicenseError = "";
            SyncLicense();
        }
        finally
        {
            IsLicenseBusy = false;
        }
    }
}
