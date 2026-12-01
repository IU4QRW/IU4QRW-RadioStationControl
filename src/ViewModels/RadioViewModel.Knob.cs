using DualRigControl.Civ;
using DualRigControl.Knob;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>La radio Icom comandata dalla manopola CrowPanel.</summary>
public sealed partial class RadioViewModel : IKnobRadio
{
    public KnobRadioState KnobState()
    {
        var step = TuneStep == AutoStep
            ? L.F($"Auto {(IsVoiceMode ? VoiceStepHz : DigitalStepHz)} Hz")
            : StepItems.First(s => (int)s.Value == TuneStep).Label;
        var tx = IsTransmitting;
        return new KnobRadioState(
            IsOnline, tx, Name, Frequency, ModeBadge, step,
            Scales.SMeterPosition(_sRaw), Scales.SMeterText(_sRaw),
            tx ? MainMeterValue : 0, tx ? MainMeterText : "",
            tx ? SwrValue : 0, tx ? Scales.Swr(_swrRaw).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "",
            IsSwrHigh);
    }

    public void KnobTune(int steps) => TuneSteps(steps);

    public void KnobChangeStep(int direction)
    {
        var index = 0;
        for (var i = 0; i < StepItems.Count; i++)
            if ((int)StepItems[i].Value == TuneStep) index = i;
        TuneStep = (int)StepItems[Math.Clamp(index + Math.Sign(direction), 0, StepItems.Count - 1)].Value;
    }
}
