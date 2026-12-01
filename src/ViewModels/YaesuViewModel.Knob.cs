using DualRigControl.Knob;

namespace DualRigControl.ViewModels;

/// <summary>La FT-991A comandata dalla manopola CrowPanel.</summary>
public sealed partial class YaesuViewModel : IKnobRadio
{
    public KnobRadioState KnobState()
    {
        var tx = IsTransmitting;
        var step = StepItems.FirstOrDefault(s => (int)s.Value == TuneStep)?.Label ?? $"{TuneStep} Hz";
        // Gli strumenti della FT-991A non sono tarati: si mostra la percentuale della scala della radio.
        return new KnobRadioState(
            IsOnline, tx, Name, HasState ? Frequency : 0, ModeBadge, step,
            HasState ? State.SMeter / 255.0 : 0, HasState ? "S " + SMeterText : "",
            tx ? PowerMeter : 0, tx ? PowerMeterText : "",
            tx ? Swr : 0, tx ? SwrText : "",
            false);
    }

    public void KnobTune(int steps) => TuneSteps(steps);

    public void KnobChangeStep(int direction)
    {
        var index = Array.IndexOf(Steps, TuneStep);
        var next = Steps[Math.Clamp((index < 0 ? 0 : index) + Math.Sign(direction), 0, Steps.Length - 1)];
        StepCommand.Execute(StepItems.First(s => (int)s.Value == next));
    }
}
