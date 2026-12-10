# Local declarative connectors

FoliCon v1 loads JSON definitions at startup. The bundled [Open Library definition](open-library/connector.json) adds **Books** to the Poster search modes. Put additional definitions in `%LocalAppData%\FoliCon\Connectors\<connector-id>\connector.json` and restart the app. Keep the folder and connector IDs stable so existing folder records can reopen by provider ID.

Use [connector.schema.json](connector.schema.json) for authoring. The host validates the same structural fields when loading a definition, then checks reserved IDs, operation-specific inputs, JSON Pointers, and declared HTTPS origins. File names are for discovery. The `id` in the definition controls routing and persistence.

- `search` issues an HTTPS GET and maps the array selected by `itemsPointer`. Bind a query parameter to `{"input":"title"}` and use `{"literal":"..."}` for fixed parameters. `totalPointer` optionally supplies the provider's total.
- `lookupById` substitutes one encoded item ID into the `{id}` endpoint path. Return a single object with the same stable item identity. Set `idPrefix` to remove a provider's namespace prefix from the mapped ID, such as `/works/`.
- `poster` selects a string or positive integer from a result and substitutes it into the `{value}` part of the HTTPS artwork URLs. `alternateArtwork` optionally selects an array of cover identifiers from the lookup response. Declare each initial artwork origin in the manifest. The selected result can load its synopsis through lookup when the search response has no overview. The overview selector accepts a string or an object with a string in its value field.
- The host resolves requests on declared public origins and limits response sizes and image dimensions. Optional artworkRedirects rules allow image redirects to a declared host and exact path or path prefix. A host may use {digits} in its first label for numbered CDN hosts. The host applies those rules only after the first artwork request and checks each redirect. Thumbnails are saved as temporary local files before presentation. The icon workflow fetches the chosen full-size cover through the same transport.

The Open Library connector uses its title search, work lookup, and Covers API. It requests a small page and uses the stable work ID, so the folder can reopen even if its name changes. For a disposable live test, select a parent with a folder named `The Hobbit` and choose **Books** in Poster mode. Enable **Show Poster Window** to inspect candidates, select a cover, and generate the icon. To reprocess the same folder, enable **Include Already Processed** in the app. CLI launches also accept `--mode book`. Marketplace publishing, updates, and pagination UI are later phases.

- [Open Library Search API](https://openlibrary.org/dev/docs/api/search)
- [Open Library Covers API](https://openlibrary.org/dev/docs/api/covers)

## Connector credentials

Set auth to {"type":"none"} for a public API. An API-key connector declares the placement and field name, with an optional HTTPS portal for obtaining the key.
For a query key, use {"type":"apiKey","placement":"query","name":"api_key"}. For a header, use {"type":"apiKey","placement":"header","name":"X-API-Key"}. A header may also specify a valuePrefix such as "Bearer " for a preissued token.

Users manage keys through **Settings → Connector credentials**. The dialog shows the destination before saving. FoliCon encrypts each key with Windows DPAPI and scopes it to the connector ID, HTTPS API origin, placement, field name, and prefix. A change to any of those fields requires entering a key for the new scope. Authenticated requests use the declared API origin and reject redirects. Artwork uses the separate unauthenticated transport.

The optional responseStatus object maps a provider's numeric response-envelope status to success, authentication errors, missing records, or rate limits. Set requestsPerHour per operation to enforce a rolling limit within the session. See the Comic Vine manifest for both examples.

## Comic Vine

The [Comic Vine definition](comic-vine/connector.json) adds **Comics** for issue searches. It saves the issue's numeric ID and reopens it through Comic Vine's issue endpoint. Choose **Comic Vine** under **Settings → Connector credentials** to add or update your personal key. Previously saved Comic Vine keys are carried forward. The cover requests use the published artwork URLs. Results link back to the issue's Comic Vine page.

Comic Vine publishes its API for non-commercial use. See the [Comic Vine API page](https://comicvine.gamespot.com/api/) for account setup and terms and the [API reference](https://comicvine.gamespot.com/api/documentation) for supported fields.
