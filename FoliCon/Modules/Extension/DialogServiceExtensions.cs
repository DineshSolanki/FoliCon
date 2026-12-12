namespace FoliCon.Modules.Extension;

[Localizable(false)]
public static class DialogServiceExtensions
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    extension(IDialogService dialogService)
    {
        public void ShowSearchResult(SearchResultDialogParams searchResultDialogParams)
        {
            Logger.Trace("ShowSearchResult called with query: {Query} and {ResultCount} loaded results",
                searchResultDialogParams.Query, searchResultDialogParams.SearchResult?.Items.Count ?? 0);
            var p = new DialogParameters
            {
                {"query", searchResultDialogParams.Query},
                {"result", searchResultDialogParams.SearchResult},
                {"searchmode", searchResultDialogParams.SearchMode},
                {"searchProviderId", searchResultDialogParams.SearchProviderId},
                {"publisherId", searchResultDialogParams.PublisherId},
                {"isHierarchySearch", searchResultDialogParams.IsHierarchySearch},
                {"isAssignmentPicker", searchResultDialogParams.IsAssignmentPicker},
                {"initialSearchText", searchResultDialogParams.InitialSearchText},
                {"folderpath", searchResultDialogParams.FolderPath},
                {"connectors", searchResultDialogParams.Connectors},
                {"allowAutomaticRetry", searchResultDialogParams.AllowAutomaticRetry},
                {"pickPoster", searchResultDialogParams.PickPoster}
            };
            dialogService.ShowDialog("SearchResult", p, searchResultDialogParams.CallBack);
        }
        public void ShowCustomIconWindow(Action<IDialogResult> callBack)
        {
            Logger.Trace("ShowCustomIconWindow called");
            dialogService.ShowDialog("CustomIcon", callBack);
        }
        public void ShowProSearchResult(string folderPath,
            List<string> fnames, List<PickedListItem> pickedTable, List<ImageToDownload> imgList, DArt dartObject,
            Action<IDialogResult> callBack)
        {
            Logger.Trace("ShowProSearchResult called with folderPath: {FolderPath} and fnames: {@Fnames}", folderPath,
                fnames);
            var p = new DialogParameters
            {
                {"folderpath", folderPath}, {"fnames", fnames}, {"pickedtable", pickedTable}, {"imglist", imgList},
                {"dartobject", dartObject}
            };

            dialogService.ShowDialog("ProSearchResult", p, callBack);
        }
        public void ShowOnboardingWizard(Action<IDialogResult> callBack)
        {
            Logger.Debug("Showing Onboarding Wizard.");
            dialogService.ShowDialog("OnboardingWizard", callBack);
        }
        public void ShowPosterIconConfig(Action<IDialogResult> callBack)
        {
            Logger.Trace("ShowPosterIconConfig called");
            dialogService.ShowDialog("PosterIconConfig", callBack);
        }
        public void ShowSubfolderProcessingConfig(Action<IDialogResult> callBack)
        {
            Logger.Trace("ShowSubfolderProcessingConfig called");
            dialogService.ShowDialog("SubfolderProcessingConfig", callBack);
        }
        public void ShowManualExplorer(string deviationId,
            DArt dartObject, Action<IDialogResult> callBack)
        {
            Logger.Trace("ShowManualExplorer called with deviationId: {DeviationId}", deviationId);
            var p = new DialogParameters
            {
                {"DeviationId", deviationId}, {"dartobject", dartObject}
            };
            dialogService.ShowDialog("ManualExplorer", p, callBack);
        }
        public void ShowAboutBox(Action<IDialogResult> callBack)
        {
            Logger.Trace("ShowAboutBox called");
            dialogService.ShowDialog("AboutBox", callBack);
        }
        public void ShowPosterPicker(PosterPickerDialogParams dialogParams)
        {
            Logger.Trace("ShowPosterPicker called with dialogParams: {@DialogParams}", dialogParams);
            var p = new DialogParameters
            {
                {"item", dialogParams.Item},
                {"connectors", dialogParams.Connectors}
            };
            dialogService.ShowDialog("PosterPicker", p, dialogParams.CallBack);
        }
        public void ShowPreviewer(Action<IDialogResult> callBack)
        {
            Logger.Trace("ShowPreviewer called");
            var p = new DialogParameters();
            dialogService.ShowDialog("Previewer", p, callBack);
        }
        public void ShowOverlayStore(Action<IDialogResult> callBack)
        {
            Logger.Trace("ShowOverlayStore called -> redirecting to FoliConStore overlays tab");
            dialogService.ShowFoliConStore(callBack, tab: "overlays");
        }
        public void ShowFoliConStore(Action<IDialogResult> callBack, string tab = "themes")
        {
            Logger.Trace("ShowFoliConStore called with tab: {Tab}", tab);
            var p = new DialogParameters { { "tab", tab } };
            dialogService.ShowDialog("FoliConStore", p, callBack);
        }
        /// <summary>
        /// Opens the Overlay Designer. Pass <paramref name="overlayJsonPath"/> to edit an existing
        /// package directly; omit it to land on the template picker.
        /// </summary>
        public void ShowOverlayDesigner(Action<IDialogResult> callBack,
            string overlayJsonPath = null)
        {
            Logger.Trace("ShowOverlayDesigner called with path: {Path}", overlayJsonPath ?? "(none)");
            var parameters = new DialogParameters();
            if (!string.IsNullOrWhiteSpace(overlayJsonPath))
            {
                parameters.Add("overlayJsonPath", overlayJsonPath);
            }

            dialogService.ShowDialog("OverlayDesigner", parameters, callBack);
        }
    }

}
