using Avalonia;
using Carina.PixelViewer.ViewModels;
using NUnit.Framework;
using System;
using System.IO;
using System.Text.Json;

namespace Carina.PixelViewer.Test.ViewModels
{
	[TestFixture]
	class ComparisonCameraTests
	{
		static JsonElement ToJsonElement(Action<Utf8JsonWriter> write)
		{
			using var stream = new MemoryStream();
			using (var writer = new Utf8JsonWriter(stream))
				write(writer);
			return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
		}


		[Test]
		public void WithCellAdjustmentComposesZoomAndOffset()
		{
			var cam = new ComparisonCamera(2.0, new Point(0.4, 0.6));
			var adjusted = cam.WithCellAdjustment(1.5, new Point(0.1, -0.2));
			Assert.That(adjusted.Zoom, Is.EqualTo(3.0).Within(1e-9));
			Assert.That(adjusted.NormalizedCenter.X, Is.EqualTo(0.5).Within(1e-9));
			Assert.That(adjusted.NormalizedCenter.Y, Is.EqualTo(0.4).Within(1e-9));
		}


		[Test]
		public void SaveLoadRoundTripsCamera()
		{
			var cam = new ComparisonCamera(2.5, new Point(0.25, 0.75));
			var json = ToJsonElement(cam.Save);
			var loaded = ComparisonCamera.Load(json);
			Assert.That(loaded.Zoom, Is.EqualTo(cam.Zoom).Within(1e-9));
			Assert.That(loaded.NormalizedCenter.X, Is.EqualTo(cam.NormalizedCenter.X).Within(1e-9));
			Assert.That(loaded.NormalizedCenter.Y, Is.EqualTo(cam.NormalizedCenter.Y).Within(1e-9));
		}


		[TestCase(0.0)]
		[TestCase(-3.0)]
		[TestCase(double.NaN)]
		public void LoadSanitizesInvalidZoom(double zoom)
		{
			var raw = double.IsNaN(zoom)
				? "{\"Zoom\":\"NaN\",\"CenterX\":0.5,\"CenterY\":0.5}"
				: $"{{\"Zoom\":{zoom},\"CenterX\":0.5,\"CenterY\":0.5}}";
			var loaded = ComparisonCamera.Load(JsonDocument.Parse(raw).RootElement);
			Assert.That(loaded.Zoom, Is.EqualTo(1.0).Within(1e-9));
		}


		[Test]
		public void LoadClampsOutOfRangeZoom()
		{
			var loaded = ComparisonCamera.Load(JsonDocument.Parse("{\"Zoom\":1e9,\"CenterX\":0.5,\"CenterY\":0.5}").RootElement);
			Assert.That(loaded.Zoom, Is.EqualTo(ComparisonCamera.MaxZoom).Within(1e-9));
			loaded = ComparisonCamera.Load(JsonDocument.Parse("{\"Zoom\":1e-9,\"CenterX\":0.5,\"CenterY\":0.5}").RootElement);
			Assert.That(loaded.Zoom, Is.EqualTo(ComparisonCamera.MinZoom).Within(1e-9));
		}


		[Test]
		public void LoadSanitizesInvalidCenter()
		{
			var loaded = ComparisonCamera.Load(JsonDocument.Parse("{\"Zoom\":2.0,\"CenterX\":\"NaN\",\"CenterY\":0.7}").RootElement);
			Assert.That(loaded.NormalizedCenter.X, Is.EqualTo(0.5).Within(1e-9));
			Assert.That(loaded.NormalizedCenter.Y, Is.EqualTo(0.7).Within(1e-9));
		}


		[Test]
		public void LoadOfNonObjectReturnsDefault()
		{
			var loaded = ComparisonCamera.Load(JsonDocument.Parse("[1,2,3]").RootElement);
			Assert.That(loaded.Zoom, Is.EqualTo(1.0).Within(1e-9));
			Assert.That(loaded.NormalizedCenter, Is.EqualTo(new Point(0.5, 0.5)));
		}

		[Test]
		public void FitScaleLettersboxesToSmallerDimension()
		{
			Assert.That(ComparisonCamera.GetFitScale(new Size(100, 100), new Size(200, 100)), Is.EqualTo(1.0).Within(1e-9));
			Assert.That(ComparisonCamera.GetFitScale(new Size(100, 50), new Size(100, 100)), Is.EqualTo(1.0).Within(1e-9));
			Assert.That(ComparisonCamera.GetFitScale(new Size(200, 200), new Size(100, 100)), Is.EqualTo(0.5).Within(1e-9));
		}

		[Test]
		public void DefaultCameraCentersImage()
		{
			var info = ComparisonCamera.Default.GetCellRenderInfo(new Size(100, 100), new Size(100, 100));
			Assert.That(info.Scale, Is.EqualTo(1.0).Within(1e-9));
			Assert.That(info.OffsetX, Is.EqualTo(0.0).Within(1e-9));
			Assert.That(info.OffsetY, Is.EqualTo(0.0).Within(1e-9));
		}

		[Test]
		public void SameSizeImagesShareIdenticalTransform()
		{
			var cam = new ComparisonCamera(2.0, new Point(0.3, 0.7));
			var image = new Size(640, 480);
			var viewport = new Size(400, 300);
			var a = cam.GetCellRenderInfo(image, viewport);
			var b = cam.GetCellRenderInfo(image, viewport);
			Assert.That(a.Scale, Is.EqualTo(b.Scale).Within(1e-9));
			Assert.That(a.OffsetX, Is.EqualTo(b.OffsetX).Within(1e-9));
			Assert.That(a.OffsetY, Is.EqualTo(b.OffsetY).Within(1e-9));
		}

		[Test]
		public void ZoomAtKeepsCursorOverSameImagePixel()
		{
			var image = new Size(400, 300);
			var viewport = new Size(400, 300);
			var cursor = new Point(120, 90);
			var cam = ComparisonCamera.Default;
			var before = cam.GetCellRenderInfo(image, viewport);
			var imgXBefore = (cursor.X - before.OffsetX) / before.Scale;
			var imgYBefore = (cursor.Y - before.OffsetY) / before.Scale;

			var zoomed = cam.ZoomAt(3.0, cursor, image, viewport);
			var after = zoomed.GetCellRenderInfo(image, viewport);
			var imgXAfter = (cursor.X - after.OffsetX) / after.Scale;
			var imgYAfter = (cursor.Y - after.OffsetY) / after.Scale;

			Assert.That(zoomed.Zoom, Is.EqualTo(3.0).Within(1e-9));
			Assert.That(imgXAfter, Is.EqualTo(imgXBefore).Within(1e-6));
			Assert.That(imgYAfter, Is.EqualTo(imgYBefore).Within(1e-6));
		}

		[Test]
		public void PanByMovesImageWithPointer()
		{
			var image = new Size(400, 300);
			var viewport = new Size(400, 300);
			var cam = new ComparisonCamera(2.0, new Point(0.5, 0.5));
			var before = cam.GetCellRenderInfo(image, viewport);
			var panned = cam.PanBy(new Vector(20, 0), image, viewport);
			var after = panned.GetCellRenderInfo(image, viewport);
			Assert.That(after.OffsetX - before.OffsetX, Is.EqualTo(20.0).Within(1e-6));
			Assert.That(after.OffsetY - before.OffsetY, Is.EqualTo(0.0).Within(1e-6));
		}

		[Test]
		public void SelectGridSizeMatchesImageCount()
		{
			Assert.That(ComparisonCamera.SelectGridSize(1), Is.EqualTo((1, 1)));
			Assert.That(ComparisonCamera.SelectGridSize(2), Is.EqualTo((1, 2)));
			Assert.That(ComparisonCamera.SelectGridSize(3), Is.EqualTo((2, 2)));
			Assert.That(ComparisonCamera.SelectGridSize(4), Is.EqualTo((2, 2)));
			Assert.That(ComparisonCamera.SelectGridSize(5), Is.EqualTo((2, 3)));
			Assert.That(ComparisonCamera.SelectGridSize(ComparisonSession.MaxImageCount), Is.EqualTo((2, 3)));
		}
	}
}
