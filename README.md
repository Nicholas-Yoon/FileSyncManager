# File Sync Manager v1.1.5

File Sync Manager is a Windows x64 utility for one-way, selective folder copying. The GitHub release includes a self-contained EXE.

## Compare and copy

1. Choose the Source Folder and Target Folder. Use **PC** for a Windows folder or **Phone** for an Android phone.
2. For a phone, unlock it and choose **File transfer (MTP)** in its USB settings. Refresh the device list if needed, open an internal storage or SD-card volume, and select the folder.
3. Select **Compare Files**. The app scans subfolders and shows only source files missing at the same relative path in the target, with total count, compared count, percentage and elapsed time (updated every second, including the initial scan). By default, existing files and empty folders are excluded. Enable **SHA-256 content comparison** to also list files with different contents at the same relative path. Different sizes are detected directly; equal-size files are hashed. Changed files start unchecked to prevent unintended replacement.
4. Select the items to transfer and choose **Copy Selected**. Relative paths are preserved, and folders needed for selected items are created. Target-only items are preserved.

Supported directions are PC to PC, phone to PC, and PC to phone. Device selection lasts for the current session. The last PC folders are saved.

Folder, timestamp, and rename support depend on the phone and storage volume. If a device rejects replacement, check the log for the retained original or its backup name. Cancellation can take until the current WPD call returns. The log records paths that could not be read or copied, including name conflicts and reparse points.

## Build

Run `dotnet publish FileSyncManager.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish` with the .NET 10 SDK on Windows.

The Windows workflow runs the comparison and copy smoke test, publishes the standalone executable, and registers it in GitHub Releases under the project version.
