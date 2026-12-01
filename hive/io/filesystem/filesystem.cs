namespace hive.io.filesystem;
/// <summary>
/// Represents a filesystem path that may refer to a file, directory, or link.
/// </summary>
public class Entry
{
	private const string notAnEntryMessage = "The path does not refer to an existing file or directory.";

	/// <summary>
	/// Gets the path represented by this entry. Relative paths remain relative until converted to an absolute path.
	/// </summary>
	public string path { get; private set; }

	/// <summary>
	/// Creates an entry for a filesystem path, whether or not that path currently exists.
	/// </summary>
	/// <param name="path">The path represented by the entry.</param>
	/// <exception cref="ArgumentException">The path is empty or consists only of whitespace.</exception>
	public Entry(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		this.path = path;
	}

	/// <summary>
	/// Gets whether the represented path is fully qualified.
	/// </summary>
	public bool isAbsolute
		=> Path.IsPathFullyQualified(path);

	/// <summary>
	/// Gets the fully qualified form of the represented path without changing this entry.
	/// </summary>
	public string absolutePath
		=> Path.GetFullPath(path);

	/// <summary>
	/// Replaces the represented path with its fully qualified form.
	/// </summary>
	public void convertToAbsolute()
	{
		path = absolutePath;
	}

	/// <summary>
	/// Creates another entry using the fully qualified form of this path.
	/// </summary>
	public Entry asAbsolute
		=> new(absolutePath);

	/// <summary>
	/// Gets whether the path refers to an existing file, directory, or link, including a dangling link.
	/// </summary>
	public bool exists
		=> File.Exists(path) || Directory.Exists(path) || isALink;

	/// <summary>
	/// Gets whether the path resolves to a file. Links to files are included.
	/// </summary>
	public bool isAFile
		=> File.Exists(path);

	/// <summary>
	/// Gets whether the path resolves to a directory. Links to directories are included.
	/// </summary>
	public bool isADirectory
		=> Directory.Exists(path);

	/// <summary>
	/// Gets whether the path is a file that is not itself a link.
	/// </summary>
	public bool isAFileExcludingLinks
		=> isAFile && !isALink;

	/// <summary>
	/// Gets whether the path is a directory that is not itself a link.
	/// </summary>
	public bool isADirectoryExcludingLinks
		=> isADirectory && !isALink;

	/// <summary>
	/// Gets whether the path is a symbolic link or another filesystem link.
	/// </summary>
	public bool isALink
	{
		get
		{
			if(getLinkTarget(new FileInfo(path)) is not null || getLinkTarget(new DirectoryInfo(path)) is not null)
				return true;
			return getAttributes(path) is { } attributes && (attributes & FileAttributes.ReparsePoint) != 0;
		}
	}

	/// <summary>
	/// Gets whether the path itself is a file link, including a dangling file link.
	/// </summary>
	public bool isFileLink
		=> isALink && !isDirectoryLink;

	/// <summary>
	/// Gets whether the path itself is a directory link, including a dangling directory link.
	/// </summary>
	public bool isDirectoryLink
		=> getLinkTarget(new DirectoryInfo(path)) is not null
			|| getAttributes(path) is { } attributes
				&& (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == (FileAttributes.Directory | FileAttributes.ReparsePoint);

	/// <summary>
	/// Creates a symbolic link at the supplied path that targets this entry.
	/// </summary>
	/// <param name="link">The path at which to create the symbolic link.</param>
	/// <returns>The entry representing the created link.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="link"/> is <see langword="null"/>.</exception>
	/// <exception cref="InvalidOperationException">This entry does not resolve to an existing file or directory.</exception>
	public Entry generateLink(Entry link)
	{
		ArgumentNullException.ThrowIfNull(link);
		string targetPath = absolutePath;
		if(isADirectory)
			Directory.CreateSymbolicLink(link.path, targetPath);
		else if(isAFile)
			File.CreateSymbolicLink(link.path, targetPath);
		else
			throw new InvalidOperationException(notAnEntryMessage);
		return link;
	}

	/// <summary>
	/// Creates an entry for a path beneath this entry without creating it on disk.
	/// </summary>
	/// <param name="path">A relative path beneath this entry.</param>
	/// <returns>The child entry.</returns>
	/// <exception cref="ArgumentException">The child path is empty, rooted, or escapes this entry.</exception>
	/// <exception cref="InvalidOperationException">This entry exists but is not a directory.</exception>
	public Entry generateChild(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		if(Path.IsPathRooted(path))
			throw new ArgumentException("A child path must be relative.", nameof(path));
		if(exists && !isADirectory)
			throw new InvalidOperationException("A child entry can only be generated beneath a directory.");

		string parentAbsolutePath = absolutePath;
		string childAbsolutePath = Path.GetFullPath(Path.Combine(parentAbsolutePath, path));
		string parentPrefix = Path.EndsInDirectorySeparator(parentAbsolutePath)
			? parentAbsolutePath
			: parentAbsolutePath + Path.DirectorySeparatorChar;
		StringComparison comparison = OperatingSystem.IsWindows()
			? StringComparison.OrdinalIgnoreCase
			: StringComparison.Ordinal;
		if(childAbsolutePath.Equals(parentAbsolutePath, comparison) || !childAbsolutePath.StartsWith(parentPrefix, comparison))
			throw new ArgumentException("The child path must remain beneath this entry.", nameof(path));
		return new Entry(childAbsolutePath);
	}

	/// <summary>
	/// Creates a new empty file at this path without overwriting an existing entry.
	/// </summary>
	/// <returns>A value from <see cref="CreationResult"/> describing the outcome.</returns>
	public int createFile()
	{
		if(exists)
			return isAFile ? CreationResult.existing : CreationResult.existingUnderWrongType;

		try
		{
			using System.IO.FileStream _ = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
			return CreationResult.successful;
		}
		catch(IOException) when(exists)
		{
			return isAFile ? CreationResult.existing : CreationResult.existingUnderWrongType;
		}
	}

	/// <summary>
	/// Creates a directory at this path, optionally including any missing parent directories.
	/// </summary>
	/// <param name="recursively">Whether to create missing parent directories.</param>
	/// <returns>A value from <see cref="CreationResult"/> describing the outcome.</returns>
	/// <exception cref="DirectoryNotFoundException">Recursive creation is disabled and the parent directory does not exist.</exception>
	public int createDirectory(bool recursively = true)
	{
		if(exists)
			return isADirectory ? CreationResult.existing : CreationResult.existingUnderWrongType;
		if(!recursively)
		{
			string parentDirectoryPath = Path.GetDirectoryName(absolutePath) ?? Path.GetPathRoot(absolutePath) ?? string.Empty;
			if(!Directory.Exists(parentDirectoryPath))
				throw new DirectoryNotFoundException($"The parent directory '{parentDirectoryPath}' does not exist.");
		}
		Directory.CreateDirectory(path);
		return CreationResult.successful;
	}

	/// <summary>
	/// Deletes the represented file, directory, or link.
	/// </summary>
	/// <param name="recursively">Whether to recursively delete the contents of a directory.</param>
	/// <returns>A value from <see cref="DeletionResult"/> describing the outcome.</returns>
	public int delete(bool recursively = true)
	{
		if(isALink)
		{
			deleteLink();
			return DeletionResult.successful;
		}
		if(isAFile)
			return deleteFile();
		if(isADirectory)
			return deleteDirectory(recursively);
		return DeletionResult.notFound;
	}

	/// <summary>
	/// Deletes this entry only when it resolves to a file; file links are deleted without deleting their targets.
	/// </summary>
	/// <returns>A value from <see cref="DeletionResult"/> describing the outcome.</returns>
	public int deleteFile()
	{
		if(!exists)
			return DeletionResult.notFound;
		if(!isAFile)
			return DeletionResult.wrongType;
		File.Delete(path);
		return DeletionResult.successful;
	}

	/// <summary>
	/// Deletes this entry only when it resolves to a directory; directory links are removed without deleting their targets.
	/// </summary>
	/// <param name="recursively">Whether to recursively delete the contents of a directory.</param>
	/// <returns>A value from <see cref="DeletionResult"/> describing the outcome.</returns>
	public int deleteDirectory(bool recursively = true)
	{
		if(!exists)
			return DeletionResult.notFound;
		if(!isADirectory)
			return DeletionResult.wrongType;
		if(isALink)
		{
			Directory.Delete(path);
			return DeletionResult.successful;
		}
		if(!recursively && Directory.EnumerateFileSystemEntries(path).Any())
			return DeletionResult.nonRecursive;
		Directory.Delete(path, recursively);
		return DeletionResult.successful;
	}

	/// <summary>
	/// Renames this entry within its current parent directory.
	/// </summary>
	/// <param name="newName">The new file or directory name, not a path.</param>
	/// <param name="retainExtension">Whether to preserve the current extension when one exists.</param>
	/// <exception cref="ArgumentException"><paramref name="newName"/> is not a valid single path component.</exception>
	/// <exception cref="InvalidOperationException">This entry does not exist or is a filesystem root.</exception>
	public void rename(string newName, bool retainExtension = true)
	{
		validateName(newName, nameof(newName));
		if(!exists)
			throw new InvalidOperationException(notAnEntryMessage);

		string rootPath = Path.GetPathRoot(absolutePath) ?? string.Empty;
		if(absolutePath.Equals(rootPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
			throw new InvalidOperationException("A filesystem root cannot be renamed.");

		string newNameWithExtension = retainExtension && extension is { Length: > 0 } currentExtension
			? Path.GetFileNameWithoutExtension(newName) + currentExtension
			: newName;
		validateName(newNameWithExtension, nameof(newName));
		string currentParentPath = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? string.Empty;
		string newPath = Path.Combine(currentParentPath, newNameWithExtension);

		if(isADirectory || (isALink && isDirectoryLink))
			Directory.Move(path, newPath);
		else
			File.Move(path, newPath);
		path = newPath;
	}

	/// <summary>
	/// Renames this entry while preserving its current extension.
	/// </summary>
	/// <param name="newName">The new base name.</param>
	public void renameWithExtension(string newName)
		=> rename(newName, true);

	/// <summary>
	/// Renames this entry using the supplied name and extension, if any.
	/// </summary>
	/// <param name="newName">The new file or directory name.</param>
	public void renameWithoutExtension(string newName)
		=> rename(newName, false);

	/// <summary>
	/// Provides result codes for file and directory creation operations.
	/// </summary>
	public static class CreationResult
	{
		/// <summary>The entry was created.</summary>
		public const int successful = 0;
		/// <summary>An entry of the requested type already exists.</summary>
		public const int existing = 1;
		/// <summary>An entry exists at the path, but it is not of the requested type.</summary>
		public const int existingUnderWrongType = 2;
	}

	/// <summary>
	/// Provides result codes for file and directory deletion operations.
	/// </summary>
	public static class DeletionResult
	{
		/// <summary>The entry was deleted.</summary>
		public const int successful = 0;
		/// <summary>The entry exists but is not of the requested type.</summary>
		public const int wrongType = 1;
		/// <summary>The directory is not empty and recursive deletion was not requested.</summary>
		public const int nonRecursive = 2;
		/// <summary>No file, directory, or link exists at the path.</summary>
		public const int notFound = 3;
	}

	/// <summary>
	/// Gets the final path component, or the root path when this entry represents a filesystem root.
	/// </summary>
	public string name
	{
		get
		{
			string trimmedPath = Path.TrimEndingDirectorySeparator(path);
			string fileName = Path.GetFileName(trimmedPath);
			return fileName.Length == 0 ? Path.GetPathRoot(trimmedPath) ?? trimmedPath : fileName;
		}
	}

	/// <summary>
	/// Gets the final path component without its extension.
	/// </summary>
	public string nameWithoutExtension
		=> Path.GetFileNameWithoutExtension(name);

	/// <summary>
	/// Gets the extension of the final path component, including the leading period, or <see langword="null"/> if it has none.
	/// </summary>
	public string? extension
	{
		get
		{
			string extension = Path.GetExtension(name);
			return extension.Length == 0 ? null : extension;
		}
	}

	/// <summary>
	/// Gets this entry's parent, or <see langword="null"/> when the path has no parent component.
	/// </summary>
	public Entry? parent
	{
		get
		{
			string? parentPath = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
			return string.IsNullOrEmpty(parentPath) ? null : new Entry(parentPath);
		}
	}

	/// <summary>
	/// Gets the parent path, or <see langword="null"/> when this entry has no parent.
	/// </summary>
	public string? parentPath
		=> parent?.path;

	/// <summary>
	/// Gets the fully qualified parent path, or <see langword="null"/> when this entry has no parent.
	/// </summary>
	public string? parentAbsolutePath
		=> parent?.absolutePath;

	/// <summary>
	/// Lists the files and directories directly contained by this directory.
	/// </summary>
	/// <param name="filter">An optional predicate; only matching entries are included.</param>
	/// <returns>The matching child entries, or <see langword="null"/> when this entry is not a directory.</returns>
	public List<Entry>? listChildren(Func<Entry, bool>? filter = null)
		=> listMatchingChildren(_ => true, filter);

	/// <summary>
	/// Lists the files directly contained by this directory. File links are included when they resolve to files.
	/// </summary>
	/// <param name="filter">An optional predicate; only matching file entries are included.</param>
	/// <returns>The matching file entries, or <see langword="null"/> when this entry is not a directory.</returns>
	public List<Entry>? listFiles(Func<Entry, bool>? filter = null)
		=> listMatchingChildren(child => child.isAFile, filter);

	/// <summary>
	/// Lists the directories directly contained by this directory. Directory links are included when they resolve to directories.
	/// </summary>
	/// <param name="filter">An optional predicate; only matching directory entries are included.</param>
	/// <returns>The matching directory entries, or <see langword="null"/> when this entry is not a directory.</returns>
	public List<Entry>? listDirectories(Func<Entry, bool>? filter = null)
		=> listMatchingChildren(child => child.isADirectory, filter);

	private List<Entry>? listMatchingChildren(Func<Entry, bool> typeFilter, Func<Entry, bool>? filter)
	{
		if(!isADirectory)
			return null;

		return Directory.EnumerateFileSystemEntries(path)
			.Select(childPath => new Entry(childPath))
			.Where(child => typeFilter(child) && (filter is null || filter(child)))
			.ToList();
	}

	private void deleteLink()
	{
		if(!isALink)
			return;
		if(isDirectoryLink)
			Directory.Delete(path);
		else
			File.Delete(path);
	}

	private static string? getLinkTarget(FileSystemInfo fileSystemInfo)
	{
		try
		{
			return fileSystemInfo.LinkTarget;
		}
		catch(IOException)
		{
			return null;
		}
		catch(UnauthorizedAccessException)
		{
			return null;
		}
	}

	private static FileAttributes? getAttributes(string path)
	{
		try
		{
			return File.GetAttributes(path);
		}
		catch(IOException)
		{
			return null;
		}
		catch(UnauthorizedAccessException)
		{
			return null;
		}
	}

	private static void validateName(string name, string parameterName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name, parameterName);
		if(name is "." or ".." || Path.IsPathRooted(name) || Path.GetFileName(name) != name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
			throw new ArgumentException("A name must be a valid single path component.", parameterName);
	}
}
