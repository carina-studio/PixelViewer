using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Carina.PixelViewer.ViewModels;
using CarinaStudio;
using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Carina.PixelViewer.Controls
{
	/// <summary>
	/// Grid of images for a <see cref="ComparisonSession"/> under a shared camera.
	/// Provides only the image grid; toolbar / parameters panel are supplied by the hosting <see cref="SessionControl"/>.
	/// </summary>
	class ComparisonImageView : UserControl
	{
		// Constants.
		const double ZoomStep = 1.25;


		// A single comparison cell.
		class Cell
		{
			public required Border Border { get; init; }
			public required Canvas Canvas { get; init; }
			public required Image Image { get; init; }
			public required Session Session { get; init; }
			public PropertyChangedEventHandler? Handler { get; set; }
			public IDisposable? BoundsToken { get; set; }
			public IDisposable? SourceBindingToken { get; set; }
		}


		// Fields.
		readonly Border cellsContainer;
		readonly List<Cell> cells = new();
		readonly List<Border> miniHistogramOverlays = new();
		ComparisonSession? comparisonSession;
		Point? dragStart;
		Size dragImageSize;
		Size dragViewportSize;
		int dragCellIndex = -1; // -1 = shared pan; >= 0 = per-cell pan


		public ComparisonImageView()
		{
			AvaloniaXamlLoader.Load(this);
			this.cellsContainer = this.FindControl<Border>("cellsContainer")!;
			this.AddHandler(PointerWheelChangedEvent, this.OnPointerWheel, RoutingStrategies.Tunnel);
			this.AddHandler(PointerPressedEvent, this.OnPointerPressed, RoutingStrategies.Tunnel);
			this.AddHandler(PointerMovedEvent, this.OnPointerMoved, RoutingStrategies.Tunnel);
			this.AddHandler(PointerReleasedEvent, this.OnPointerReleased, RoutingStrategies.Tunnel);
		}


		// Build the grid of cells for the current comparison session.
		void BuildCells()
		{
			this.ClearCells();
			if (this.comparisonSession is not { } session)
				return;
			var (rows, columns) = ComparisonCamera.SelectGridSize(session.Images.Count);
			var grid = new UniformGrid { Rows = rows, Columns = columns };
			foreach (var image in session.Images)
			{
				var imageControl = new Image();
				RenderOptions.SetBitmapInterpolationMode(imageControl, BitmapInterpolationMode.HighQuality);
				var sourceBindingToken = imageControl.Bind(Image.SourceProperty, new Binding(nameof(Session.RenderedImage)) { Source = image });
				var canvas = new Canvas
				{
					Background = Brushes.Black,
					ClipToBounds = true,
				};
				canvas.Children.Add(imageControl);

				// Mini RGB histogram overlay in top-left corner of each cell
				var miniHistogram = new BitmapHistogramsView
				{
					Width = 88,
					Height = 44,
					IsRedHistogramVisible = true,
					IsGreenHistogramVisible = true,
					IsBlueHistogramVisible = true,
					IsLuminanceHistogramVisible = false,
				};
				miniHistogram.Bind(DataContextProperty, new Binding(nameof(Session.Histograms)) { Source = image });
				var histogramOverlay = new Border
				{
					Background = new SolidColorBrush(0x80000000),
					CornerRadius = new CornerRadius(3),
					Padding = new Thickness(2),
					Opacity = 0.7,
					Child = miniHistogram,
				};
				Canvas.SetLeft(histogramOverlay, 4);
				Canvas.SetTop(histogramOverlay, 4);
				canvas.Children.Add(histogramOverlay);
				this.miniHistogramOverlays.Add(histogramOverlay);

				var cellGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
				var header = new TextBlock
				{
					Margin = new Thickness(4),
					TextTrimming = TextTrimming.CharacterEllipsis,
				};
				header.Bind(TextBlock.TextProperty, new Binding(nameof(Session.Title)) { Source = image });
				Grid.SetRow(header, 0);
				Grid.SetRow(canvas, 1);
				cellGrid.Children.Add(header);
				cellGrid.Children.Add(canvas);
				var border = new Border
				{
					BorderBrush = Brushes.Gray,
					BorderThickness = new Thickness(1),
					Child = cellGrid,
				};
				grid.Children.Add(border);

				var cell = new Cell { Border = border, Canvas = canvas, Image = imageControl, Session = image, SourceBindingToken = sourceBindingToken };
				cell.Handler = (_, e) =>
				{
					if (e.PropertyName == nameof(Session.RenderedImage))
						this.OnCellRenderedImageChanged(cell);
					else if (e.PropertyName == nameof(Session.ImageDisplayRotation)
						|| e.PropertyName == nameof(Session.IsImageFlippedX)
						|| e.PropertyName == nameof(Session.IsImageFlippedY))
						this.ApplyCellTransforms(cell);
				};
				image.PropertyChanged += cell.Handler;
				cell.BoundsToken = canvas.GetObservable(BoundsProperty).Subscribe(_ => this.RefreshCell(cell));
				this.cells.Add(cell);
			}
			this.cellsContainer.Child = grid;
			if (session.SelectedImage is null && session.Images.Count > 0)
				session.SelectedImage = session.Images[0];
			this.UpdateSelection();
			this.RefreshCells();
			this.SyncReferenceCell();
			foreach (var c in this.cells)
				this.ApplyCellTransforms(c);
		}


		// Detach and clear all cells.
		void ClearCells()
		{
			foreach (var cell in this.cells)
			{
				if (cell.Handler is not null)
					cell.Session.PropertyChanged -= cell.Handler;
				cell.BoundsToken = cell.BoundsToken.DisposeAndReturnNull();
				cell.SourceBindingToken = cell.SourceBindingToken.DisposeAndReturnNull();
			}
			this.cells.Clear();
			this.miniHistogramOverlays.Clear();
			this.cellsContainer.Child = null;
		}


		// Size of the session's rendered image in pixels.
		static Size CellImageSize(Cell cell) =>
			cell.Session.RenderedImage is { } bmp ? new Size(bmp.PixelSize.Width, bmp.PixelSize.Height) : default;


		// When flip preview is active, cell 0's layout (camera, image size) is redirected
		// to the preview source cell so that its per-cell zoom/pan is visible.
		Cell GetEffectiveCell(Cell cell)
		{
			if (this.cells.Count > 0 && cell == this.cells[0]
				&& this.comparisonSession?.PreviewedImageIndex is int idx
				&& idx > 0 && idx < this.cells.Count)
				return this.cells[idx];
			return cell;
		}


		/// <inheritdoc/>
		protected override void OnDataContextChanged(EventArgs e)
		{
			base.OnDataContextChanged(e);
			if (this.comparisonSession is not null)
				this.comparisonSession.PropertyChanged -= this.OnComparisonSessionPropertyChanged;
			this.comparisonSession = this.DataContext as ComparisonSession;
			if (this.comparisonSession is not null)
				this.comparisonSession.PropertyChanged += this.OnComparisonSessionPropertyChanged;
			this.BuildCells();
		}


		// Called when a property of the comparison session changed.
		void OnComparisonSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName == nameof(ComparisonSession.Camera))
				this.RefreshCells();
			else if (e.PropertyName == nameof(ComparisonSession.SelectedImage))
				this.UpdateSelection();
			else if (e.PropertyName == nameof(ComparisonSession.PreviewedImageIndex))
				this.SyncReferenceCell();
		}


		// Called when the rendered image of a cell's session changed.
		void OnCellRenderedImageChanged(Cell cell)
		{
			this.RefreshCell(cell);
			var previewIndex = this.comparisonSession?.PreviewedImageIndex;
			if (previewIndex.HasValue)
			{
				var cellIndex = this.cells.IndexOf(cell);
				if (cellIndex == 0 || cellIndex == previewIndex.Value)
					this.SyncReferenceCell();
			}
		}


		void OnPointerWheel(object? sender, PointerWheelEventArgs e)
		{
			if (this.comparisonSession is not { } session)
				return;
			var isCtrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
			foreach (var cell in this.cells)
			{
				var pos = e.GetPosition(cell.Canvas);
				if (pos.X < 0 || pos.Y < 0 || pos.X > cell.Canvas.Bounds.Width || pos.Y > cell.Canvas.Bounds.Height)
					continue;
				var effectiveCell = this.GetEffectiveCell(cell);
				var imgSize = CellImageSize(effectiveCell);
				if (imgSize.Width <= 0 || imgSize.Height <= 0)
					continue;
				var factor = e.Delta.Y > 0 ? ZoomStep : 1 / ZoomStep;
				if (isCtrl)
				{
					// Per-cell zoom
					var cellIndex = this.cells.IndexOf(effectiveCell);
					var effective = session.GetCellEffectiveCamera(cellIndex);
					var newZoom = Math.Clamp(effective.Zoom * factor, ComparisonCamera.MinZoom, ComparisonCamera.MaxZoom);
					session.ZoomCell(cellIndex, newZoom, pos, imgSize, cell.Canvas.Bounds.Size);
					this.RefreshCell(cell);
				}
				else
				{
					// Shared zoom
					var newZoom = Math.Clamp(session.Camera.Zoom * factor, ComparisonCamera.MinZoom, ComparisonCamera.MaxZoom);
					session.Camera = session.Camera.ZoomAt(newZoom, pos, imgSize, cell.Canvas.Bounds.Size);
				}
				e.Handled = true;
				return;
			}
		}


		void OnPointerPressed(object? sender, PointerPressedEventArgs e)
		{
			if (this.comparisonSession is not { } session || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
				return;
			var isCtrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
			foreach (var cell in this.cells)
			{
				var pos = e.GetPosition(cell.Canvas);
				if (pos.X < 0 || pos.Y < 0 || pos.X > cell.Canvas.Bounds.Width || pos.Y > cell.Canvas.Bounds.Height)
					continue;
				session.SelectedImage = cell.Session;
				var effectiveCell = this.GetEffectiveCell(cell);
				this.dragStart = e.GetPosition(this);
				this.dragImageSize = CellImageSize(effectiveCell);
				this.dragViewportSize = cell.Canvas.Bounds.Size;
				this.dragCellIndex = isCtrl ? this.cells.IndexOf(effectiveCell) : -1;
				e.Handled = true;
				return;
			}
		}


		void OnPointerMoved(object? sender, PointerEventArgs e)
		{
			if (this.comparisonSession is not { } session || this.dragStart is not { } start)
			{
				this.UpdatePixelSelection(e);
				return;
			}
			if (this.dragImageSize.Width <= 0 || this.dragImageSize.Height <= 0)
				return;
			var cur = e.GetPosition(this);
			var delta = cur - start;
			if (this.dragCellIndex >= 0)
			{
				session.PanCell(this.dragCellIndex, delta, this.dragImageSize, this.dragViewportSize);
				if (this.dragCellIndex < this.cells.Count)
					this.RefreshCell(this.cells[this.dragCellIndex]);
			}
			else
			{
				// Shared pan: move every cell's per-cell offset by the same viewport delta.
				// Each cell's effective camera ensures 1:1 tracking regardless of image size,
				// aspect ratio, or per-cell zoom. GetEffectiveCell deduplicates when the
				// flip preview maps two display cells to the same underlying session.
				var last = -1;
				for (var i = 0; i < this.cells.Count; i++)
				{
					var targetCell = this.GetEffectiveCell(this.cells[i]);
					var idx = this.cells.IndexOf(targetCell);
					if (idx == last)
						continue;
					last = idx;
					session.PanCell(idx, delta, CellImageSize(targetCell), this.cells[i].Canvas.Bounds.Size);
				}
				this.RefreshCells();
			}
			this.dragStart = cur;
		}


		// Report the hovered pixel position to every cell (same viewport position, each
		// cell's own effective camera) so pixel values can be compared across images.
		void UpdatePixelSelection(PointerEventArgs e)
		{
			var hoveredPos = default(Point);
			var isHovering = false;
			foreach (var cell in this.cells)
			{
				var pos = e.GetPosition(cell.Canvas);
				if (pos.X < 0 || pos.Y < 0 || pos.X > cell.Canvas.Bounds.Width || pos.Y > cell.Canvas.Bounds.Height)
					continue;
				hoveredPos = pos;
				isHovering = true;
				break;
			}
			for (var i = 0; i < this.cells.Count; i++)
			{
				var cell = this.cells[i];
				if (!isHovering)
				{
					cell.Session.SelectRenderedImagePixel(-1, -1);
					continue;
				}
				var effectiveCell = this.GetEffectiveCell(cell);
				var imgSize = CellImageSize(effectiveCell);
				if (imgSize.Width <= 0 || imgSize.Height <= 0
					|| this.GetCellEffectiveCameraRaw(this.cells.IndexOf(effectiveCell)) is not { } cam)
				{
					cell.Session.SelectRenderedImagePixel(-1, -1);
					continue;
				}
				var info = cam.GetCellRenderInfo(imgSize, cell.Canvas.Bounds.Size);
				if (info.Scale <= 0)
				{
					cell.Session.SelectRenderedImagePixel(-1, -1);
					continue;
				}
				var imgX = (int)((hoveredPos.X - info.OffsetX) / info.Scale);
				var imgY = (int)((hoveredPos.Y - info.OffsetY) / info.Scale);
				cell.Session.SelectRenderedImagePixel(imgX, imgY);
			}
		}


		void OnPointerReleased(object? sender, PointerReleasedEventArgs e) { this.dragStart = null; this.dragCellIndex = -1; }


		// Recompute layout of one cell image from the shared camera.
		void RefreshCell(Cell cell)
		{
			var effectiveCell = this.GetEffectiveCell(cell);
			var camera = this.GetCellEffectiveCameraRaw(this.cells.IndexOf(effectiveCell));
			if (camera is not { } cam) return;
			var imgSize = CellImageSize(effectiveCell);
			if (imgSize.Width <= 0 || imgSize.Height <= 0)
				return;
			var info = cam.GetCellRenderInfo(imgSize, cell.Canvas.Bounds.Size);
			cell.Image.Width = imgSize.Width * info.Scale;
			cell.Image.Height = imgSize.Height * info.Scale;
			Canvas.SetLeft(cell.Image, info.OffsetX);
			Canvas.SetTop(cell.Image, info.OffsetY);
		}


		ComparisonCamera? GetCellEffectiveCameraRaw(int cellIndex)
		{
			var session = this.comparisonSession;
			if (session is null || cellIndex < 0 || cellIndex >= session.Images.Count)
				return null;
			return session.GetCellEffectiveCamera(cellIndex);
		}


		// Apply rotation and flip transforms to a single cell's image.
		void ApplyCellTransforms(Cell cell)
		{
			var scaleX = cell.Session.IsImageFlippedX ? -1 : 1;
			var scaleY = cell.Session.IsImageFlippedY ? -1 : 1;
			var angle = cell.Session.ImageDisplayRotation;
			var transformGroup = new TransformGroup();
			transformGroup.Children.Add(new ScaleTransform(scaleX, scaleY));
			transformGroup.Children.Add(new RotateTransform(angle));
			cell.Image.RenderTransformOrigin = RelativePoint.Center;
			cell.Image.RenderTransform = transformGroup;
		}


		// Recompute layout of every cell image from the shared camera.
		void RefreshCells()
		{
			foreach (var cell in this.cells)
				this.RefreshCell(cell);
		}


		/// <summary>Reset the shared camera to fit-and-center and clear per-cell adjustments.</summary>
		public void FitToViewport()
		{
			if (this.comparisonSession is not { } session)
				return;
			session.ResetCellAdjustments();
			session.Camera = ComparisonCamera.Default;
			this.RefreshCells();
		}


		/// <summary>Show or hide the mini RGB histogram overlays in all cells.</summary>
		public void SetMiniHistogramsVisible(bool visible)
		{
			foreach (var overlay in this.miniHistogramOverlays)
				overlay.IsVisible = visible;
		}


		/// <summary>Zoom the shared camera by a factor.</summary>
		public void ZoomBy(double factor)
		{
			if (this.comparisonSession is { } session)
			{
				var newZoom = Math.Clamp(session.Camera.Zoom * factor, ComparisonCamera.MinZoom, ComparisonCamera.MaxZoom);
				session.Camera = new ComparisonCamera(newZoom, session.Camera.NormalizedCenter);
			}
		}


		/// <summary>Zoom the shared camera so 1 image pixel maps to 1 screen pixel.</summary>
		public void ZoomToOneToOne()
		{
			if (this.comparisonSession is not { } session)
				return;
			foreach (var cell in this.cells)
			{
				var fit = ComparisonCamera.GetFitScale(CellImageSize(cell), cell.Canvas.Bounds.Size);
				if (fit > 0)
				{
					session.Camera = new ComparisonCamera(1.0 / fit, session.Camera.NormalizedCenter);
					return;
				}
			}
		}


		// Update selected-cell highlight.
		void UpdateSelection()
		{
			var selected = this.comparisonSession?.SelectedImage;
			foreach (var cell in this.cells)
			{
				var isSelected = cell.Session == selected;
				cell.Border.BorderBrush = isSelected ? Brushes.DodgerBlue : Brushes.Gray;
				cell.Border.BorderThickness = new Thickness(isSelected ? 2 : 1);
			}
		}


		// When PreviewedImageIndex changes, swap the bitmap shown by the reference cell
		// (Cell 0). GetEffectiveCell ensures layout uses the preview source's camera/image size.
		void SyncReferenceCell()
		{
			if (this.comparisonSession is not { } session || this.cells.Count == 0)
				return;
			var cell0 = this.cells[0];
			var previewIndex = session.PreviewedImageIndex;
			cell0.SourceBindingToken = cell0.SourceBindingToken.DisposeAndReturnNull();
			if (previewIndex.HasValue && previewIndex.Value > 0 && previewIndex.Value < session.Images.Count)
				cell0.Image.Source = session.Images[previewIndex.Value].RenderedImage;
			else
			{
				cell0.Image.ClearValue(Image.SourceProperty);
				cell0.SourceBindingToken = cell0.Image.Bind(Image.SourceProperty, new Binding(nameof(Session.RenderedImage)) { Source = cell0.Session });
			}
			this.RefreshCell(cell0);
		}
	}
}
