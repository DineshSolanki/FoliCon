namespace FoliCon.Modules.Extension;

[Localizable(false)]
public static class Extensions
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    public static string WithoutExt(this string str) => Path.GetFileNameWithoutExtension(str);

    extension<T>(IEnumerable<T> source)
    {
        /// <summary>
        /// https://stackoverflow.com/a/15275682/8076598
        /// </summary>
        public IEnumerable<T> OrderBySequence<TId>(IEnumerable<TId> order,
            Func<T, TId> idSelector)
        {
            var lookup = source.ToLookup(idSelector, t => t);
            foreach (var id in order)
            {
                foreach (var t in lookup[id])
                {
                    yield return t;
                }
            }
        }
        /// <summary>
        /// https://stackoverflow.com/a/13257600/8076598
        /// </summary>
        public ObservableCollection<T> ToObservableCollection() =>
        [
            .. source
        ];
    }

    public static async Task<Bitmap> GetBitmap(this HttpResponseMessage responseMessage)
    {
        Logger.Trace("GetBitmap from HttpResponseMessage");
        var stream = await responseMessage.Content.ReadAsStreamAsync();
        var bitmap = new Bitmap(stream);
        Logger.Trace("GetBitmap from HttpResponseMessage - done");
        return bitmap;
    }

    public static void SentryConfig(this LoggingConfiguration config, bool enableSentry)
    {
        var target = config.AllTargets.FirstOrDefault(t => t.Name.Equals("sentry", StringComparison.OrdinalIgnoreCase));
        if (enableSentry)
        {
            LogUtils.InitializeSentry();
            if (target is null)
            {
                var sentryTarget = LogUtils.GetSentryTarget();
                config.AddTarget(sentryTarget);
                config.AddRuleForAllLevels(sentryTarget);
                LogManager.Configuration = config;
            }

            Logger.Debug("Sentry enabled");
        }
        else
        {
            if (target == null && !LogUtils.IsSentryInitialized)
            {
                return;
            }

            if (target != null)
            {
                config.RemoveTarget("sentry");
                LogManager.Configuration = config;
            }

            LogUtils.ShutdownSentry();
            Logger.Debug("Sentry disabled");
        }
    }
}
