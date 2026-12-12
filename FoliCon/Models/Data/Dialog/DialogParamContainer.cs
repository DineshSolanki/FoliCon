namespace FoliCon.Models.Data.Dialog;

public class DialogParamContainer
{
    public Action<IDialogResult> CallBack { get; set; } = _ => { };
}
