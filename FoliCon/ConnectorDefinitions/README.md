# Declarative connectors

Install Open Library or Comic Vine from **Store → Connectors** to add **Books** or **Comics** to the Poster search modes. Previously saved folder references and API keys still use the same connector IDs after installation. For development, put local definitions in `%LocalAppData%\FoliCon\Connectors\<connector-id>\connector.json` and restart the app.

Use [connector.schema.json](connector.schema.json) for authoring. The host validates the same structural fields when loading a definition, then checks reserved IDs, operation-specific inputs, JSON Pointers, and declared HTTPS origins. File names are for discovery. The `id` in the definition controls routing and persistence.

- `search` issues an HTTPS GET and maps the array selected by `itemsPointer`. Bind a query parameter to `{"input":"title"}` and use `{"literal":"..."}` for fixed parameters. `totalPointer` optionally supplies the provider's total.
- Use `mapping.titleFallbacks` for up to four alternate JSON Pointers when the primary title is missing or blank. A fallback can point to a localized title object, in which case FoliCon uses the first nonblank title in that object.
- To opt into one-based search paging, add `"pagination":{"pageParameter":"page","pageSizeParameter":"limit","pageSize":12}` to the search operation. For zero-based offsets, use `"offsetParameter":"offset"` instead of `pageParameter`. Leave both paging query parameters out of `query`. FoliCon requests subsequent pages as the user scrolls and can fill a list when its first page is too short to scroll. It uses the total or a short page to detect the end. Numbered pages require FoliCon 5.4.1 and offset paging requires 5.4.2.
- `lookupById` substitutes one encoded item ID into the `{id}` endpoint path. Return a single object with the same stable item identity. Set `idPrefix` to remove a provider's namespace prefix from the mapped ID, such as `/works/`.
- `poster` selects a string or positive integer from a result and substitutes it into the `{value}` part of the HTTPS artwork URLs. `alternateArtwork` selects an array from the lookup response. For cover IDs, provide thumbnail and full URL templates. For image objects, provide JSON Pointers in url.full and optionally url.thumbnail. Declare each initial artwork origin in the manifest. The selected result can load its synopsis through lookup when the search response has no overview. The overview selector accepts a string or an object with a string in its value field.
- The host resolves requests on declared public origins and limits response sizes and image dimensions. Optional artworkRedirects rules allow image redirects to a declared host and exact path or path prefix. A host may use {digits} in its first label for numbered CDN hosts. The host applies those rules only after the first artwork request and checks each redirect. Thumbnails are saved as temporary local files before presentation. The icon workflow fetches the chosen full-size cover through the same transport.

The [Open Library package](https://github.com/DineshSolanki/FoliCon-Overlays/blob/main/connectors/packages/open-library/1.1.0.json) uses its title search, work lookup, and Covers API. It requests a small page and uses the stable work ID, so the folder can reopen even if its name changes. For a disposable live test, select a parent with a folder named `The Hobbit` and choose **Books** in Poster mode. Enable **Show Poster Window** to inspect candidates, select a cover, and generate the icon. To reprocess the same folder, enable **Include Already Processed** in the app. CLI launches also accept `--mode book`.

The [search fixture](examples/open-library-search.json) and [work lookup fixture](examples/open-library-work.json) illustrate the fields used by the reference definition.

- [Open Library Search API](https://openlibrary.org/dev/docs/api/search)
- [Open Library Covers API](https://openlibrary.org/dev/docs/api/covers)

Connectors that declare the same media-kind ID appear under one Search Mode entry. When several are enabled, the Provider picker offers Automatic routing and each provider individually. FoliCon remembers the choice for that media kind. Automatic tries configured providers in order and continues after an empty result or rate limit. A folder with a saved connector reference reopens through that connector.

Use operationsByKind when two declared media kinds need different search or lookup endpoints under one connector and credential. A search operation can declare titlePatterns as an ordered list of regular expressions. Each expression matches the whole input and must capture title. An optional year capture supplies a four-digit year. Set matchTitleYear to true to filter against the mapping's year field. When an issue capture is present, FoliCon keeps the full query and uses title, issue, and year to rank results.

Patterns run case-insensitively with .NET's non-backtracking engine, so features such as lookarounds and backreferences are unsupported. Each operation allows up to eight patterns of 256 characters each. Titles longer than 512 characters and titles with no match pass through as entered. Older manifests that omit titlePatterns retain the original year and issue conventions.

## Connector credentials

Set auth to {"type":"none"} for a public API. An API-key connector declares the placement and field name, with an optional HTTPS portal for obtaining the key.
For a query key, use {"type":"apiKey","placement":"query","name":"api_key"}. For a header, use {"type":"apiKey","placement":"header","name":"X-API-Key"}. A header may also specify a valuePrefix such as "Bearer " for a preissued token.

Users manage keys through **Settings → Connector credentials**. The dialog shows the destination before saving. FoliCon encrypts each key with Windows DPAPI and scopes it to the connector ID, HTTPS API origin, placement, field name, and prefix. A change to any of those fields requires entering a key for the new scope. Authenticated requests use the declared API origin and reject redirects. Artwork uses the separate unauthenticated transport.

The optional responseStatus object maps a provider's numeric response-envelope status to success, authentication errors, missing records, or rate limits. Set requestsPerHour per operation to enforce a rolling limit within the session. See the Comic Vine manifest for both examples.

## Marketplace catalog format

The connector repository accepts a configured public HTTPS catalog URL. A v1 catalog has schemaVersion set to 1 and a connectors array. Each entry provides id, displayName, mediaKinds (an array of media-kind IDs), version, minimumAppVersion, optional maximumAppVersion, packageUrl, and sha256. Versions use three numeric components and app compatibility bounds are inclusive.

Publish each release as a version-specific JSON file on the same HTTPS origin as the catalog. The sha256 field contains the 64-digit hexadecimal SHA-256 digest of the exact published bytes. The definition must match the catalog's ID, version, and media kinds.

The installer asks its caller to approve the first installation and changes to API origins, artwork origins or redirect rules, and API-key scope. It stages approved versions under %LocalAppData%\FoliCon\ConnectorStore and activates them with a separate record. The registry reads that record on startup. It uses the selected marketplace version for matching IDs and excludes disabled entries. Rollback restores the previously approved version. Credentials and info.folicon references stay separate from the installed files.

Open **Store → Connectors** to install, update, enable, disable, roll back, configure, or uninstall a marketplace connector. FoliCon prompts with the approved destinations before installing or changing network access. New workflows use the current version, and a workflow already in progress keeps the version it started with. Uninstalling removes the connector's packages and routing while retaining saved folder references and credentials. Reinstall to resolve those references again.

Use `folicon://connector/install?id=open-library` or `folicon://connector/install?id=comic-vine` to open the deep-link install dialog. It resolves the connector through the official catalog and asks for network approval when required.

The app reads the [release catalog in the FoliCon Store repository](https://github.com/DineshSolanki/FoliCon-Overlays/blob/main/connectors/catalog.json). FoliCon 5.4.1 and later also read the [supplemental catalog](https://github.com/DineshSolanki/FoliCon-Overlays/blob/main/connectors/catalog-5.4.1.json) and show the latest compatible version of each connector. Publish paging packages in the supplemental catalog so FoliCon 5.4 can still install the earlier release. Publish the catalog and versioned package together and preserve LF line endings so the package digest matches the bytes served by GitHub.

Publish offset-paged packages in [`catalog-5.4.2.json`](https://github.com/DineshSolanki/FoliCon-Overlays/blob/main/connectors/catalog-5.4.2.json). The Store reads connector descriptions and author credits from the optional [`metadata.json`](https://github.com/DineshSolanki/FoliCon-Overlays/blob/main/connectors/metadata.json) file alongside the catalogs. It uses `schemaVersion: 1` and a `connectors` array of objects with `id`, `author`, and `description`. Metadata is keyed by connector ID and does not change package versions or download digests.

## Comic Vine

The [Comic Vine package](https://github.com/DineshSolanki/FoliCon-Overlays/blob/main/connectors/packages/comic-vine/1.9.0.json) adds **Comics** with **Volumes** selected by default. A folder such as Batman v2016 searches for Batman and matches the volume's start year. Volume results show the publisher and issue count. Select **Issues** for queries such as Batman #50. CLI launches accept --mode comic-volume for volumes, while --mode comic continues to search issues. FoliCon saves the selected volume or issue ID and uses its corresponding endpoint when reopening a folder.

For an existing hierarchy such as DC > Batman > Batman v2016, choose **Publisher & series** and select the DC folder. Pick the publisher's artwork, then choose a representative cover for each immediate series folder. Volume and issue folders deeper in the hierarchy are untouched. CLI launches can use `--mode comic-publisher`.

A connector can add a **Find** option by declaring its kind under `mediaKinds`, defining any endpoint overrides under `operationsByKind`, and adding an entry to `findOptions`. The entry's `mediaType` groups it in the main picker, `kind` identifies its operation and saved provider preference, and `displayName` labels the Find entry. Use `isDefault` for one option per media type. Comics opens on Volumes whenever that option is available. Providers share a Find entry when they use the same kind, media type, and workflow.

For **Publisher & series**, the option's `kind` searches publishers and `seriesKind` searches for representative covers through the same provider. The series mappings supply `publisherId` using the same ID as the publisher result. Optional `skipTitleKinds` checks the declared title patterns before treating an immediate child folder as a series. FoliCon applies artwork to the selected publisher and eligible immediate series folders.

An optional `description` displays below Find when the option is selected. When multiple providers share an option, the description comes from the selected provider, or from the first provider used by Automatic.

Find options can supply a `translations` object keyed by language tag. Each entry can translate `displayName`, `description`, or both. FoliCon resolves each field separately using the selected UI culture, then its parent cultures, then the base text in the definition. For example, Spanish uses `es-MX` before `es`. Option and provider IDs stay fixed across languages. Translate shared controls such as Find and Provider in FoliCon's language resources.

A title query binding can add a fixed `prefix` before URL encoding, such as `name:` for Comic Vine's publisher filter. Marketplace packages that use `findOptions` should declare the first FoliCon version that supports it as their minimum app version.

Choose **Comic Vine** under **Settings → Connector credentials** to add or update your personal key. Previously saved Comic Vine keys are carried forward. Cover requests use the published artwork URLs. Results link back to the appropriate Comic Vine page.

Comic Vine publishes its API for non-commercial use. See the [Comic Vine API page](https://comicvine.gamespot.com/api/) for account setup and terms and the [API reference](https://comicvine.gamespot.com/api/documentation) for supported fields.

**Show More Images** lists the primary cover followed by the unique images returned in the issue's associated_images array. The picker loads previews as you scroll. Comic Vine supplies variant covers and may include other related artwork in that same array.

## AniList and MangaDex

Copy each definition to `%LocalAppData%\FoliCon\Connectors\<connector-id>\connector.json` and restart FoliCon. [AniList](examples/anilist/connector.json) supplies **Anime** and **Manga**. [MangaDex](examples/mangadex/connector.json) also supplies **Manga**. When both are installed, the Manga provider picker offers **Automatic**, **AniList**, and **MangaDex**. Each connector saves a stable reference for folder reopening.

- AniList uses a `POST` operation with a `graphQl` object. Set `document` to a named `query FoliCon` and map variables to `title`, `id`, or `integerId`. Search paging binds its configured fields into the GraphQL variables. A boolean `nextPagePointer` can control continuation. A lookup can map `trailer.id` and `trailer.site` to show a provider's YouTube trailer in Search Results. GraphQL operations currently use public APIs. [AniList GraphQL documentation](https://docs.anilist.co/guide/graphql/)
- MangaDex uses a bracketed REST parameter `includes[]` and a `poster.values` object. Each named value has a JSON Pointer and can select the first matching element in an array. The example combines a manga ID and the cover filename to request 256 px thumbnails and 512 px JPEGs for icon creation. An optional `poster.original` URL template selects the file for **Preview Full Size**, which streams the original at its native resolution. When `poster.original` is omitted, Preview Full Size uses the `full` URL. [MangaDex relationship documentation](https://gitlab.com/mangadex-pub/mangadex-api-docs/blob/main/3-enumerations.md)
