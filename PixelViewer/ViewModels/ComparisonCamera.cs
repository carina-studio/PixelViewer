using Avalonia;
using System;
using System.Text.Json;

namespace Carina.PixelViewer.ViewModels
{
	/// <summary>
	/// Result of mapping an image into a cell viewport under a shared camera.
	/// </summary>
	readonly struct CellRenderInfo
	{
		public CellRenderInfo(double scale, double offsetX, double offsetY)
		{
			this.Scale = scale;
			this.OffsetX = offsetX;
			this.OffsetY = offsetY;
		}

		/// <summary>Effective scale applied to the native-resolution image bitmap.</summary>
		public double Scale { get; }

		/// <summary>X offset (viewport coordinates) of the scaled image's top-left corner.</summary>
		public double OffsetX { get; }

		/// <summary>Y offset (viewport coordinates) of the scaled image's top-left corner.</summary>
		public double OffsetY { get; }
	}


	/// <summary>
	/// Immutable shared-camera state for image comparison. Pure math, no UI dependency.
	/// </summary>
	readonly struct ComparisonCamera
	{
		public ComparisonCamera(double zoom, Point normalizedCenter)
		{
			this.Zoom = zoom;
			this.NormalizedCenter = normalizedCenter;
		}

		/// <summary>Zoom factor relative to fit-to-cell (1.0 == fit).</summary>
		public double Zoom { get; }

		/// <summary>Normalized (0..1) center point in image space shown at the viewport center.</summary>
		public Point NormalizedCenter { get; }

		/// <summary>Minimum allowed zoom factor.</summary>
		public const double MinZoom = 0.1;

		/// <summary>Maximum allowed zoom factor.</summary>
		public const double MaxZoom = 20.0;

		/// <summary>Default camera: fit, centered.</summary>
		public static readonly ComparisonCamera Default = new(1.0, new Point(0.5, 0.5));

		/// <summary>Return a new camera composed with per-cell extra adjustments.</summary>
		public ComparisonCamera WithCellAdjustment(double extraZoom, Point extraOffset) =>
			new(this.Zoom * extraZoom, new Point(this.NormalizedCenter.X + extraOffset.X, this.NormalizedCenter.Y + extraOffset.Y));

		/// <summary>Save the camera as a JSON object.</summary>
		public void Save(Utf8JsonWriter writer)
		{
			writer.WriteStartObject();
			writer.WriteNumber("Zoom", this.Zoom);
			writer.WriteNumber("CenterX", this.NormalizedCenter.X);
			writer.WriteNumber("CenterY", this.NormalizedCenter.Y);
			writer.WriteEndObject();
		}

		/// <summary>Load a camera from a JSON object, sanitizing invalid values.</summary>
		public static ComparisonCamera Load(JsonElement json)
		{
			if (json.ValueKind != JsonValueKind.Object)
				return Default;
			var zoom = 1.0;
			var cx = 0.5;
			var cy = 0.5;
			if (json.TryGetProperty("Zoom", out var z) && z.ValueKind == JsonValueKind.Number && z.TryGetDouble(out var zv) && double.IsFinite(zv) && zv > 0)
				zoom = Math.Clamp(zv, MinZoom, MaxZoom);
			if (json.TryGetProperty("CenterX", out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var xv) && double.IsFinite(xv))
				cx = xv;
			if (json.TryGetProperty("CenterY", out var y) && y.ValueKind == JsonValueKind.Number && y.TryGetDouble(out var yv) && double.IsFinite(yv))
				cy = yv;
			return new ComparisonCamera(zoom, new Point(cx, cy));
		}

		/// <summary>Scale that makes the whole image fit inside the viewport (letterboxed).</summary>
		public static double GetFitScale(Size image, Size viewport)
		{
			if (image.Width <= 0 || image.Height <= 0 || viewport.Width <= 0 || viewport.Height <= 0)
				return 1.0;
			return Math.Min(viewport.Width / image.Width, viewport.Height / image.Height);
		}

		/// <summary>Compute the scale and top-left offset for drawing the image in the viewport.</summary>
		public CellRenderInfo GetCellRenderInfo(Size image, Size viewport)
		{
			var scale = GetFitScale(image, viewport) * this.Zoom;
			var offsetX = viewport.Width / 2 - this.NormalizedCenter.X * image.Width * scale;
			var offsetY = viewport.Height / 2 - this.NormalizedCenter.Y * image.Height * scale;
			return new CellRenderInfo(scale, offsetX, offsetY);
		}

		/// <summary>Return a new camera zoomed to <paramref name="newZoom"/> while keeping the image pixel under <paramref name="cursor"/> fixed.</summary>
		public ComparisonCamera ZoomAt(double newZoom, Point cursor, Size image, Size viewport)
		{
			if (image.Width <= 0 || image.Height <= 0)
				return new ComparisonCamera(newZoom, this.NormalizedCenter);
			var oldInfo = this.GetCellRenderInfo(image, viewport);
			var imgX = (cursor.X - oldInfo.OffsetX) / oldInfo.Scale;
			var imgY = (cursor.Y - oldInfo.OffsetY) / oldInfo.Scale;
			var newScale = GetFitScale(image, viewport) * newZoom;
			var cx = (viewport.Width / 2 - (cursor.X - imgX * newScale)) / (image.Width * newScale);
			var cy = (viewport.Height / 2 - (cursor.Y - imgY * newScale)) / (image.Height * newScale);
			return new ComparisonCamera(newZoom, new Point(cx, cy));
		}

		/// <summary>Return a new camera panned so the image follows a pointer drag of <paramref name="viewportDelta"/>.</summary>
		public ComparisonCamera PanBy(Vector viewportDelta, Size image, Size viewport)
		{
			if (image.Width <= 0 || image.Height <= 0)
				return this;
			var info = this.GetCellRenderInfo(image, viewport);
			var dcx = -viewportDelta.X / (image.Width * info.Scale);
			var dcy = -viewportDelta.Y / (image.Height * info.Scale);
			return new ComparisonCamera(this.Zoom, new Point(this.NormalizedCenter.X + dcx, this.NormalizedCenter.Y + dcy));
		}

		/// <summary>Grid (rows, columns) for a given number of images (1..6).</summary>
		public static (int Rows, int Columns) SelectGridSize(int count) => count switch
		{
			<= 1 => (1, 1),
			2 => (1, 2),
			3 or 4 => (2, 2),
			_ => (2, 3),
		};
	}
}
