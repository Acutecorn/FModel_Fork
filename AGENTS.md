# FModel material dependency export

## Branch and baseline

- Work in `material-dependency-export`. Do not merge into `dev` until explicitly authorized.
- Base FModel revision: `394a2445dca47339352a326f82579ca6da38fde3`.
- CUE4Parse pinned revision: `cdfa8a2d2cb351331b017f15e0deeca53dc6ea6f`, unchanged.
- Preserve existing conversion behavior when supplemental options are off.

## Current implementation

- Independent opt-in original-package and asset-properties JSON outputs.
- Session overrides and persisted defaults share the existing export options control.
- Mesh slots seed the supplemental material pass automatically; a new Material context-menu export seeds it directly.
- The supplemental pass runs after the ordinary conversion session, using CUE4Parse's provider `SavePackage` for package and associated payload bytes and serializing the package's exports like FModel's Properties action.
- Traversal follows parsed tagged properties and known native material fields, including hard and soft references, arrays, structs, sets and maps. Package imports are a conservative fallback for known material-related asset classes. Only materials, material functions/layers and material graph subobjects are traversed recursively; other explicitly referenced assets are leaves.
- Package and object deduplication and a queue prevent cycles in this supplemental traversal. Deduplication is always enabled for safety.
- The existing auto-export attached materials control still controls the standard material JSON/texture pipeline. A direct Material export currently always requests the standard processed JSON; the supplemental format switches do not suppress it.
- Newly discovered textures can be converted with existing texture settings in a separate session, skipping successful preceding texture exports. This preserves the original conversion session's queue identity and avoids a CUE4Parse fork.
- Output paths normally preserve provider paths. With that option off, raw/property packages are grouped in deterministic hashed package folders so identical names and payloads cannot collide. Converted files retain their original conversion paths.
- Manifests record source and target object paths, package path, class, relationship/property, output files, and unresolved references. Each report is overwritten on each completed supplemental run in that output directory.
- Cancellation is checked throughout traversal/writes and forwarded to the texture conversion session. A single provider read/serialization/write may not be interruptible.
- A branch-only GitHub Actions workflow builds and uploads a Windows test artifact without invoking upstream releases or deployment secrets.

## Verification

- Source APIs were checked against the pinned submodule revision.
- Modified XAML documents were parsed as XML locally. The workspace has no .NET SDK or Windows WPF runtime; a Windows Actions build and real-game runtime tests remain mandatory.
- Cooked packages can omit shader graph/editor data. Fallback import scanning can overinclude related assets at the package level and does not enumerate every native reference or every UE5 save realm. Package extraction is best effort for the provider, including IoStore; this does not recreate stripped shader graphs.

## Manual test checklist

1. Run the branch Actions build and obtain the artifact. Extract it to a separate folder; run the new FModel.exe with .NET 10 Desktop Runtime if required.
2. Configure the game and required mappings/keys normally. In the existing export options, enable Original Unreal packages and Asset properties JSON, all dependency categories, both reports and Preserve original Unreal directory structure. Use a fresh output directory.
3. Export one skeletal mesh (e.g. Capra) via Model. Confirm existing mesh, material JSON and texture output still exists alongside raw material packages and .properties.json files. Inspect material_dependencies.json and missing_material_dependencies.json.
4. Repeat for a static mesh and a direct Material context-menu export. Check multiple slots, shared parents and functions, texture folders and associated package payloads.
5. Repeat with supplemental export formats disabled; mesh and material conversion should match the original branch, with no new supplemental output. Also test each format separately and with auto-export attached materials off.
6. Disable dependency categories individually: supplemental raw/properties export should omit that category; standard converted material/texture behavior intentionally remains unchanged.
7. Queue two meshes sharing a material, remove one from the queue, run, and verify package deduplication and queue removal. Cancel a larger dependency export and confirm the session returns to an idle state.
8. Test PAK and IoStore separately. Confirm both original files and referenced dependencies against FModel's manual raw extraction.
9. Test Save as default and reset to default in the export options.

## Remaining work

- Confirm Windows CI compiles, fix any build issues, then validate runtime on actual packages.
- Validate root tracking for any exporters invoked outside FModel's main assets/folder export command.
- Verify native material function/layer and UE5 realm references against real samples; improve coverage or use a submodule fork if the public API is insufficient.
- Implement full independence for the direct Material processed-JSON switch, improve per-dependency progress and automated traversal tests, and consider additional processed material JSON for dependency assets.
