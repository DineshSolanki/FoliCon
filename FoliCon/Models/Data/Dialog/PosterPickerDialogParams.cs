using FoliCon.Modules.Connectors;

namespace FoliCon.Models.Data.Dialog;

public class PosterPickerDialogParams : DialogParamContainer
{
    internal ListItem Item { get; init; }
    internal ConnectorRegistry Connectors { get; init; }
}
