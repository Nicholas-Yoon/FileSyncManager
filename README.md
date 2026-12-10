# File Sync Manager v1.1.1

File Sync Manager is a Windows x64 utility for one-way, selective folder copying. The GitHub release includes a self-contained EXE.

## Compare and copy

1. Choose the Source Folder and Target Folder. Use **Browse PC** for a Windows folder or **Browse phone** for an Android phone.
2. For a phone, unlock it and choose **File transfer (MTP)** in its USB settings. Refresh the device list if needed, open an internal storage or SD-card volume, and select the folder.
3. Select **Compare Files**. The app scans subfolders and shows new or changed files and missing empty folders. Target-newer files start unchecked.
4. Select the items to transfer and choose **Copy Selected**. Relative paths are preserved, and folders needed for selected items are created. Target-only items are preserved.

Supported directions are PC to PC, phone to PC, and PC to phone. Device selection lasts for the current session. The last PC folders are saved.

Fast comparison uses size and modification time, with a two-second tolerance on transfers involving a phone. Files with missing timestamps are shown for review. Use **SHA-256 content comparison** to compare bytes. This streams files from both sides and can take longer over USB.

Folder, timestamp, and rename support depend on the phone and storage volume. If a device rejects replacement, check the log for the retained original or its backup name. Cancellation can take until the current WPD call returns. The log records paths that could not be read or copied, including name conflicts and reparse points.

## Build

Run `dotnet publish FileSyncManager.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish` with the .NET 10 SDK on Windows.

The Windows workflow runs the comparison and copy smoke test, publishes the standalone executable, and registers it in GitHub Releases under the project version.
