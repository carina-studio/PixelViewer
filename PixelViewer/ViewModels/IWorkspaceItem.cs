using System;
using System.ComponentModel;
using System.Text.Json;
using System.Threading.Tasks;

namespace Carina.PixelViewer.ViewModels
{
	/// <summary>
	/// A top-level item that can occupy a tab in a <see cref="Workspace"/>
	/// (either a single-image <see cref="Session"/> or a <see cref="ComparisonSession"/>).
	/// </summary>
	interface IWorkspaceItem : INotifyPropertyChanged
	{
		/// <summary>Activate the item; returns a token that deactivates it when disposed.</summary>
		IDisposable Activate();

		/// <summary>User-defined custom title, or null to use the derived <see cref="Title"/>.</summary>
		string? CustomTitle { get; set; }

		/// <summary>Save the item's state as a JSON object.</summary>
		void SaveState(Utf8JsonWriter writer);

		/// <summary>Displayed title.</summary>
		string? Title { get; }

		/// <summary>Wait for any pending necessary tasks (e.g. rendering) before disposal.</summary>
		Task WaitForNecessaryTasksAsync();
	}
}
