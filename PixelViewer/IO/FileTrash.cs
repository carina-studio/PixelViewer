using Carina.PixelViewer.Native;
using CarinaStudio;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.IO;

/// <summary>
/// Move files to the trash of the system, which is the Recycle Bin on Windows.
/// </summary>
static class FileTrash
{
	/// <summary>
	/// Restriction which prevents a file from being moved to the trash.
	/// </summary>
	public enum Restriction
	{
		/// <summary>
		/// No restriction is known.
		/// </summary>
		None,
		/// <summary>
		/// The file is locked.
		/// </summary>
		Locked,
		/// <summary>
		/// The user has no permission to remove the file from its folder.
		/// </summary>
		NoPermission,
	}


	/// <summary>
	/// Check the restriction which prevents the given file from being moved to the trash.
	/// </summary>
	/// <param name="filePath">Path of the file.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Task of checking, the result is the restriction found.</returns>
	/// <remarks>Only the restrictions which can be checked cheaply are reported: the lock and the permission of the folder on macOS, and the permission of the folder on Linux. Nothing is checked on Windows, so moving may still fail.</remarks>
	public static Task<Restriction> CheckRestrictionAsync(string filePath, CancellationToken cancellationToken) => Task.Run(() =>
	{
		// check lock
		cancellationToken.ThrowIfCancellationRequested();
		var fullPath = Path.GetFullPath(filePath);
		if (OperatingSystem.IsMacOS() && IsLockedOnMacOS(fullPath))
			return Restriction.Locked;

		// check permission of folder
		var directoryPath = Path.GetDirectoryName(fullPath);
		if (directoryPath is not null)
		{
			if (OperatingSystem.IsMacOS() && MacOS.access(directoryPath, MacOS.W_OK | MacOS.X_OK) != 0)
				return Restriction.NoPermission;
			if (OperatingSystem.IsLinux() && Linux.access(directoryPath, Linux.W_OK | Linux.X_OK) != 0)
				return Restriction.NoPermission;
		}
		return Restriction.None;
	}, cancellationToken);


	// Create autoreleased NSURL of given file, which must be called inside an autorelease pool.
	static IntPtr CreateFileUrlOnMacOS(string filePath)
	{
		var path = MacOS.objc_msgSend(MacOS.objc_getClass("NSString"), MacOS.sel_registerName("stringWithUTF8String:"), filePath);
		var url = path != IntPtr.Zero
			? MacOS.objc_msgSend(MacOS.objc_getClass("NSURL"), MacOS.sel_registerName("fileURLWithPath:"), path)
			: IntPtr.Zero;
		if (url == IntPtr.Zero)
			throw new IOException($"Unable to create URL of '{filePath}'.");
		return url;
	}


	// Escape given path as URL for the information file of the freedesktop.org trash.
	static string EscapeTrashPathOnLinux(string path) =>
		string.Join('/', path.Split('/').Select(Uri.EscapeDataString));


	// Check whether the file is locked by the user or not.
	static bool IsLockedOnMacOS(string filePath)
	{
		var pool = MacOS.objc_autoreleasePoolPush();
		try
		{
			// get key of resource value
			var foundation = NativeLibrary.Load(MacOS.FoundationLib);
			var key = Marshal.ReadIntPtr(NativeLibrary.GetExport(foundation, "NSURLIsUserImmutableKey"));

			// get resource value
			var url = CreateFileUrlOnMacOS(filePath);
			if (!MacOS.objc_msgSend(url, MacOS.sel_registerName("getResourceValue:forKey:error:"), out var value, key, out _))
				return false;
			return value != IntPtr.Zero && MacOS.objc_msgSendBool(value, MacOS.sel_registerName("boolValue"));
		}
		finally
		{
			MacOS.objc_autoreleasePoolPop(pool);
		}
	}


	// Move file to the Recycle Bin through SHFileOperation.
	static void MoveToRecycleBinOnWindows(string filePath)
	{
		// move to Recycle Bin
		var operation = new Win32.SHFILEOPSTRUCT
		{
			wFunc = Win32.FO.DELETE,
			pFrom = $"{Path.GetFullPath(filePath)}\0",
			fFlags = Win32.FOF.ALLOWUNDO | Win32.FOF.NOCONFIRMATION | Win32.FOF.NOERRORUI | Win32.FOF.SILENT,
		};
		var result = Win32.SHFileOperation(ref operation);

		// check result
		if (result != 0)
			throw new IOException($"Unable to move '{filePath}' to the Recycle Bin, error: 0x{result:X}.");
		if (operation.fAnyOperationsAborted)
			throw new IOException($"Moving '{filePath}' to the Recycle Bin was aborted.");
	}


	/// <summary>
	/// Move the given file to the trash.
	/// </summary>
	/// <param name="filePath">Path of the file.</param>
	/// <param name="cancellationToken">Cancellation token to cancel moving before it starts.</param>
	/// <returns>Task of moving the file.</returns>
	/// <exception cref="IOException">The file cannot be moved to the trash.</exception>
	/// <exception cref="PlatformNotSupportedException">No trash is supported on current platform.</exception>
	public static Task MoveToTrashAsync(string filePath, CancellationToken cancellationToken) => Task.Run(() =>
	{
		// check file
		cancellationToken.ThrowIfCancellationRequested();
		if (!File.Exists(filePath))
			throw new FileNotFoundException($"File '{filePath}' does not exist.", filePath);

		// move to trash
		if (OperatingSystem.IsWindows())
			MoveToRecycleBinOnWindows(filePath);
		else if (OperatingSystem.IsMacOS())
			MoveToTrashOnMacOS(filePath);
		else if (OperatingSystem.IsLinux())
			MoveToTrashOnLinux(filePath);
		else
			throw new PlatformNotSupportedException("No trash is supported on current platform.");
	}, cancellationToken);


	// Move file to the home trash defined by the freedesktop.org Trash specification.
	static void MoveToTrashOnLinux(string filePath)
	{
		// prepare directories of trash
		var dataHomePath = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
		if (string.IsNullOrEmpty(dataHomePath))
			dataHomePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
		var trashPath = Path.Combine(dataHomePath, "Trash");
		var filesPath = Path.Combine(trashPath, "files");
		var infoPath = Path.Combine(trashPath, "info");
		Directory.CreateDirectory(filesPath);
		Directory.CreateDirectory(infoPath);

		// reserve name in trash by creating its information file
		var fullPath = Path.GetFullPath(filePath);
		var fileName = Path.GetFileName(fullPath);
		var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(fileName);
		var extension = Path.GetExtension(fileName);
		string trashedFilePath;
		string infoFilePath;
		FileStream infoStream;
		for (var i = 1; ; ++i)
		{
			// select name
			var name = i == 1 ? fileName : $"{fileNameWithoutExtension}.{i}{extension}";
			trashedFilePath = Path.Combine(filesPath, name);
			infoFilePath = Path.Combine(infoPath, $"{name}.trashinfo");
			if (File.Exists(trashedFilePath) || Directory.Exists(trashedFilePath))
				continue;

			// create information file
			try
			{
				infoStream = new FileStream(infoFilePath, FileMode.CreateNew, FileAccess.Write);
				break;
			}
			catch (IOException) when (File.Exists(infoFilePath))
			{
			}
		}

		// write information and move file
		try
		{
			using (infoStream)
				infoStream.Write(Encoding.UTF8.GetBytes($"[Trash Info]\nPath={EscapeTrashPathOnLinux(fullPath)}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n"));
			File.Move(fullPath, trashedFilePath);
		}
		catch
		{
			Global.RunWithoutError(() => File.Delete(infoFilePath));
			throw;
		}
	}


	// Move file to the trash through NSFileManager.
	static void MoveToTrashOnMacOS(string filePath)
	{
		var pool = MacOS.objc_autoreleasePoolPush();
		try
		{
			// move to trash
			var url = CreateFileUrlOnMacOS(filePath);
			var fileManager = MacOS.objc_msgSend(MacOS.objc_getClass("NSFileManager"), MacOS.sel_registerName("defaultManager"));
			if (MacOS.objc_msgSend(fileManager, MacOS.sel_registerName("trashItemAtURL:resultingItemURL:error:"), url, IntPtr.Zero, out var error))
				return;

			// report error
			var description = IntPtr.Zero;
			if (error != IntPtr.Zero)
			{
				var nsDescription = MacOS.objc_msgSend(error, MacOS.sel_registerName("localizedDescription"));
				if (nsDescription != IntPtr.Zero)
					description = MacOS.objc_msgSend(nsDescription, MacOS.sel_registerName("UTF8String"));
			}
			throw new IOException(description != IntPtr.Zero
				? Marshal.PtrToStringUTF8(description)
				: $"Unable to move '{filePath}' to the trash.");
		}
		finally
		{
			MacOS.objc_autoreleasePoolPop(pool);
		}
	}
}
