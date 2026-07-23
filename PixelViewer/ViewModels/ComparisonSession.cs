using Avalonia;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.Profiles;
using CarinaStudio;
using CarinaStudio.AppSuite;
using CarinaStudio.Collections;
using CarinaStudio.Threading;
using CarinaStudio.ViewModels;
using CarinaStudio.Windows.Input;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.Json;

namespace Carina.PixelViewer.ViewModels
{
	/// <summary>
	/// A workspace item that compares 2..6 images side-by-side under a shared camera.
	/// </summary>
	class ComparisonSession : ViewModel<IAppSuiteApplication>, IWorkspaceItem, ISessionOwner
	{
		/// <summary>
		/// Maximum number of images in a comparison.
		/// </summary>
		public const int MaxImageCount = 6;


		/// <summary>Property of <see cref="Camera"/>.</summary>
		public static readonly ObservableProperty<ComparisonCamera> CameraProp = ObservableProperty.Register<ComparisonSession, ComparisonCamera>(nameof(Camera), ComparisonCamera.Default);
		/// <summary>Property of <see cref="CustomTitle"/>.</summary>
		public static readonly ObservableProperty<string?> CustomTitleProp = ObservableProperty.Register<ComparisonSession, string?>(nameof(CustomTitle));
		/// <summary>Property of <see cref="EffectiveScreenColorSpace"/>.</summary>
		public static readonly ObservableProperty<ColorSpace> EffectiveScreenColorSpaceProp = ObservableProperty.Register<ComparisonSession, ColorSpace>(nameof(EffectiveScreenColorSpace), ColorSpace.Default);
		/// <summary>Property of <see cref="SelectedImage"/>.</summary>
		public static readonly ObservableProperty<Session?> SelectedImageProp = ObservableProperty.Register<ComparisonSession, Session?>(nameof(SelectedImage));
		/// <summary>Property of <see cref="PreviewedImageIndex"/>.</summary>
		public static readonly ObservableProperty<int?> PreviewedImageIndexProp = ObservableProperty.Register<ComparisonSession, int?>(nameof(PreviewedImageIndex));


		// Fields.
		readonly List<Session> images = new();
		int activationCount;
		readonly List<IDisposable> imageActivationTokens = new();
		readonly double[] cellExtraZoom = new double[MaxImageCount];
		readonly Point[] cellExtraOffset = new Point[MaxImageCount];
		readonly Dictionary<Session, ImageRenderingProfile> pendingProfiles = new();
		readonly Observer<ColorSpace> screenColorSpaceObserver;
		IDisposable? screenColorSpaceObserverToken;


		/// <summary>Create a comparison session for the given image files.</summary>
		public ComparisonSession(IAppSuiteApplication app, IReadOnlyList<string> fileNames, ImageRenderingProfile? profile = null) : base(app)
		{
			this.Images = ListExtensions.AsReadOnly(this.images);
			this.screenColorSpaceObserver = new(cs => this.SetValue(EffectiveScreenColorSpaceProp, cs));
			for (var i = 0; i < MaxImageCount; i++)
				this.cellExtraZoom[i] = 1.0;
			foreach (var fileName in fileNames)
				this.AddImage(fileName, profile);
			this.UpdateTitle();
		}


		/// <summary>Restore a comparison session from saved JSON state.</summary>
		public ComparisonSession(IAppSuiteApplication app, JsonElement savedState) : base(app)
		{
			this.Images = ListExtensions.AsReadOnly(this.images);
			this.screenColorSpaceObserver = new(cs => this.SetValue(EffectiveScreenColorSpaceProp, cs));
			for (var i = 0; i < MaxImageCount; i++)
				this.cellExtraZoom[i] = 1.0;
			if (savedState.TryGetProperty(nameof(Images), out var imagesJson) && imagesJson.ValueKind == JsonValueKind.Array)
			{
				foreach (var imageJson in imagesJson.EnumerateArray())
				{
					if (this.images.Count >= MaxImageCount)
						break;
					var session = new Session(this.Application, imageJson) { Owner = this };
					session.PropertyChanged += this.OnChildSessionPropertyChanged;
					this.images.Add(session);
				}
			}
			if (savedState.TryGetProperty(nameof(Camera), out var camJson))
				this.SetValue(CameraProp, ComparisonCamera.Load(camJson));
			if (savedState.TryGetProperty("CellAdjustments", out var cellsJson) && cellsJson.ValueKind == JsonValueKind.Array)
			{
				var index = 0;
				foreach (var cellJson in cellsJson.EnumerateArray())
				{
					if (index >= MaxImageCount)
						break;
					if (cellJson.ValueKind == JsonValueKind.Object)
					{
						if (cellJson.TryGetProperty("Zoom", out var z) && z.ValueKind == JsonValueKind.Number && z.TryGetDouble(out var zv) && double.IsFinite(zv) && zv > 0)
							this.cellExtraZoom[index] = zv;
						var ox = 0.0;
						var oy = 0.0;
						if (cellJson.TryGetProperty("OffsetX", out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var xv) && double.IsFinite(xv))
							ox = xv;
						if (cellJson.TryGetProperty("OffsetY", out var y) && y.ValueKind == JsonValueKind.Number && y.TryGetDouble(out var yv) && double.IsFinite(yv))
							oy = yv;
						this.cellExtraOffset[index] = new Point(ox, oy);
					}
					++index;
				}
			}
			if (savedState.TryGetProperty(nameof(CustomTitle), out var ct) && ct.ValueKind == JsonValueKind.String)
				this.SetValue(CustomTitleProp, ct.GetString());
			this.UpdateTitle();
		}


		// Create a child session for a file and add it (respecting the max).
		void AddImage(string fileName, ImageRenderingProfile? profile)
		{
			if (this.images.Count >= MaxImageCount)
				return;
			var session = new Session(this.Application, null) { Owner = this };
			session.PropertyChanged += this.OnChildSessionPropertyChanged;
			this.images.Add(session);
			if (profile != null)
			{
				// Defer profile application until after the source opens (auto-detection completes).
				this.pendingProfiles[session] = profile;
			}
			if (!session.OpenSourceFileCommand.TryExecute(new Session.SourceFileParam { FileName = fileName }))
				this.Logger.LogError("Unable to open '{fileName}' in comparison", fileName);
		}


		// Called when property of a child session changed.
		void OnChildSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (sender is not Session session)
				return;
			switch (e.PropertyName)
			{
				case nameof(Session.IsSourceOpened):
					// Deferred profile application: wait for source to finish auto-detecting, then apply the user-selected profile.
					// A profile auto-detected from the file content takes precedence over the user-selected one.
					if (session.IsSourceOpened && this.pendingProfiles.TryGetValue(session, out var profile))
					{
						this.pendingProfiles.Remove(session);
						if (!session.Profile.IsFileFormat)
							session.Profile = profile;
					}
					break;
				case nameof(Session.SourceFileName):
					this.UpdateTitle();
					break;
			}
		}


		/// <inheritdoc/>
		public IDisposable Activate()
		{
			this.VerifyAccess();
			this.VerifyDisposed();
			if (this.activationCount++ == 0)
			{
				foreach (var session in this.images)
					this.imageActivationTokens.Add(session.Activate());
			}
			return new ActivationToken(this);
		}


		/// <summary>Shared camera state.</summary>
		public ComparisonCamera Camera
		{
			get => this.GetValue(CameraProp);
			set => this.SetValue(CameraProp, value);
		}


		/// <summary>Get the effective camera for a cell (shared camera + its per-cell extra adjustments).</summary>
		public ComparisonCamera GetCellEffectiveCamera(int cellIndex)
		{
			var cam = this.Camera;
			if (cellIndex < 0 || cellIndex >= this.images.Count)
				return cam;
			return cam.WithCellAdjustment(this.cellExtraZoom[cellIndex], this.cellExtraOffset[cellIndex]);
		}


		/// <summary>Clear per-cell zoom/pan adjustments of all cells.</summary>
		public void ResetCellAdjustments()
		{
			for (var i = 0; i < MaxImageCount; i++)
			{
				this.cellExtraZoom[i] = 1.0;
				this.cellExtraOffset[i] = default;
			}
		}


		/// <summary>
		/// Apply a per-cell zoom so that the image pixel under <paramref name="cursor"/> stays fixed.
		/// </summary>
		public void ZoomCell(int cellIndex, double newZoom, Point cursor, Size image, Size viewport)
		{
			if (cellIndex < 0 || cellIndex >= this.images.Count)
				return;
			var sharedZoom = this.Camera.Zoom;
			if (!double.IsFinite(sharedZoom) || sharedZoom <= 0)
				return;
			var effective = this.GetCellEffectiveCamera(cellIndex);
			var zoomed = effective.ZoomAt(newZoom, cursor, image, viewport);
			this.cellExtraZoom[cellIndex] = zoomed.Zoom / sharedZoom;
			this.cellExtraOffset[cellIndex] = new Point(
				zoomed.NormalizedCenter.X - this.Camera.NormalizedCenter.X,
				zoomed.NormalizedCenter.Y - this.Camera.NormalizedCenter.Y);
		}


		/// <summary>
		/// Apply a per-cell pan by a drag delta in viewport coordinates.
		/// </summary>
		public void PanCell(int cellIndex, Vector delta, Size image, Size viewport)
		{
			if (cellIndex < 0 || cellIndex >= this.images.Count)
				return;
			var effective = this.GetCellEffectiveCamera(cellIndex);
			var panned = effective.PanBy(delta, image, viewport);
			this.cellExtraOffset[cellIndex] = new Point(
				panned.NormalizedCenter.X - this.Camera.NormalizedCenter.X,
				panned.NormalizedCenter.Y - this.Camera.NormalizedCenter.Y);
		}


		/// <inheritdoc/>
		public string? CustomTitle
		{
			get => this.GetValue(CustomTitleProp);
			set
			{
				this.SetValue(CustomTitleProp, value);
				this.UpdateTitle();
			}
		}


		// Deactivate: dispose all image activation tokens.
		void Deactivate()
		{
			if (this.activationCount <= 0 || --this.activationCount > 0)
				return;
			foreach (var token in this.imageActivationTokens)
				token.Dispose();
			this.imageActivationTokens.Clear();
		}


		/// <inheritdoc/>
		protected override void Dispose(bool disposing)
		{
			this.screenColorSpaceObserverToken = this.screenColorSpaceObserverToken.DisposeAndReturnNull();
			this.activationCount = 0;
			foreach (var token in this.imageActivationTokens)
				token.Dispose();
			this.imageActivationTokens.Clear();
			foreach (var session in this.images)
			{
				session.PropertyChanged -= this.OnChildSessionPropertyChanged;
				session.Dispose();
			}
			this.images.Clear();
			this.pendingProfiles.Clear();
			base.Dispose(disposing);
		}


		/// <inheritdoc/>
		public ColorSpace EffectiveScreenColorSpace => this.GetValue(EffectiveScreenColorSpaceProp);


		/// <inheritdoc/>
		public IObservable<ColorSpace> GetEffectiveScreenColorSpaceObservable() =>
			this.GetValueAsObservable(EffectiveScreenColorSpaceProp);


		/// <summary>Child image sessions (1..4).</summary>
		public IList<Session> Images { get; }


		// Mirror the owning workspace's screen color space into this comparison so that
		// child sessions (which subscribe to this comparison) always get updates.
		protected override void OnOwnerChanged(ViewModel? prevOwner, ViewModel? newOwner)
		{
			base.OnOwnerChanged(prevOwner, newOwner);
			this.screenColorSpaceObserverToken = this.screenColorSpaceObserverToken.DisposeAndReturnNull();
			this.screenColorSpaceObserverToken = (newOwner as ISessionOwner)?.GetEffectiveScreenColorSpaceObservable().Subscribe(this.screenColorSpaceObserver);
		}


		/// <inheritdoc/>
		public IEnumerable<Session> OwnedSessions => this.images;


		/// <summary>Currently selected image (for per-cell configuration).</summary>
		public Session? SelectedImage
		{
			get => this.GetValue(SelectedImageProp);
			set => this.SetValue(SelectedImageProp, value);
		}


		/// <summary>When non-null, the reference cell (Cell 0) shows this image instead of its own (A↔B flip preview).</summary>
		public int? PreviewedImageIndex
		{
			get => this.GetValue(PreviewedImageIndexProp);
			set => this.SetValue(PreviewedImageIndexProp, value);
		}


		/// <summary>
		/// Get title of the comparison.
		/// </summary>
		public string? Title { get; private set; }


		/// <inheritdoc/>
		public void SaveState(Utf8JsonWriter writer)
		{
			writer.WriteStartObject();
			writer.WriteString("Type", "Comparison");
			writer.WritePropertyName(nameof(Images));
			writer.WriteStartArray();
			foreach (var session in this.images)
				session.SaveState(writer);
			writer.WriteEndArray();
			writer.WritePropertyName(nameof(Camera));
			this.Camera.Save(writer);
			writer.WritePropertyName("CellAdjustments");
			writer.WriteStartArray();
			for (var i = 0; i < this.images.Count; i++)
			{
				writer.WriteStartObject();
				writer.WriteNumber("Zoom", this.cellExtraZoom[i]);
				writer.WriteNumber("OffsetX", this.cellExtraOffset[i].X);
				writer.WriteNumber("OffsetY", this.cellExtraOffset[i].Y);
				writer.WriteEndObject();
			}
			writer.WriteEndArray();
			if (this.CustomTitle != null)
				writer.WriteString(nameof(CustomTitle), this.CustomTitle);
			writer.WriteEndObject();
		}


		// Recompute the derived title from child file names.
		void UpdateTitle()
		{
			// check state
			if (this.IsDisposed)
				return;

			// generate title
			var title = this.CustomTitle;
			if (string.IsNullOrWhiteSpace(title))
			{
				var names = new List<string>();
				foreach (var session in this.images)
					names.Add(session.SourceFileName is { } fileName ? Path.GetFileName(fileName) : "?");
				title = names.Count > 0 ? string.Join(" | ", names) : "Comparison";
			}

			// update property
			if (this.Title != title)
			{
				this.Title = title;
				this.OnPropertyChanged(nameof(this.Title));
			}
		}


		// Token that deactivates the comparison when disposed.
		class ActivationToken(ComparisonSession session) : IDisposable
		{
			bool isDisposed;
			public void Dispose()
			{
				if (this.isDisposed)
					return;
				this.isDisposed = true;
				session.Deactivate();
			}
		}
	}
}
