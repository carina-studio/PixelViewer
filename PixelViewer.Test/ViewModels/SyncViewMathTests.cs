using Avalonia;
using Carina.PixelViewer.ViewModels;
using NUnit.Framework;
using System;

namespace Carina.PixelViewer.Test.ViewModels;

/// <summary>
/// Tests of <see cref="SyncViewMath"/>.
/// </summary>
[TestFixture]
class SyncViewMathTests
{
	/// <summary>
	/// Test for selecting scale of images of different aspect ratios, which cover the same area.
	/// </summary>
	[Test]
	public void DifferentAspectRatioTest()
	{
		// select scale
		var scale = SelectScaleByVisualSize(1, new Size(400, 100), new Size(200, 200));
		Assert.That(scale, Is.EqualTo(1).Within(0.0001), "Images covering the same area should keep their scale.");

		// check area
		scale = SelectScaleByVisualSize(0.5, new Size(300, 200), new Size(400, 400));
		var area = (300 / 0.5 * scale) * (200 / 0.5 * scale);
		Assert.That(area, Is.EqualTo(400.0 * 400).Within(0.01), "The image should cover the same area as the image of the leader.");
	}


	/// <summary>
	/// Test for getting the relative centre.
	/// </summary>
	[Test]
	public void GettingRelativeCenterTest()
	{
		Assert.That(SyncViewMath.GetRelativeCenter(new Point(50, 150), new Size(200, 300)), Is.EqualTo(new Vector(0.25, 0.5)));
		Assert.That(SyncViewMath.GetRelativeCenter(new Point(-10, 400), new Size(200, 300)), Is.EqualTo(new Vector(0, 1)), "The centre should be clamped into the image.");
		Assert.That(SyncViewMath.GetRelativeCenter(new Point(10, 10), new Size(0, 300)), Is.Null, "An empty image has no relative centre.");
	}


	/// <summary>
	/// Test for invalid scale or sizes.
	/// </summary>
	[Test]
	public void InvalidParametersTest()
	{
		Assert.That(SelectScaleByVisualSize(double.NaN, new Size(100, 100), new Size(100, 100)), Is.NaN);
		Assert.That(SelectScaleByVisualSize(0, new Size(100, 100), new Size(100, 100)), Is.NaN);
		Assert.That(SelectScaleByVisualSize(1, new Size(0, 100), new Size(100, 100)), Is.NaN);
		Assert.That(SelectScaleByVisualSize(1, new Size(100, 100), new Size(100, double.PositiveInfinity)), Is.NaN);
	}


	/// <summary>
	/// Test for the position of a pixel in images which are rotated and flipped.
	/// </summary>
	[Test]
	public void PixelPositionInOrientationTest()
	{
		// the first pixel of an image of 4x2 pixels, whose centre is at (0.125, 0.25)
		var imageSize = new Size(4, 2);
		Check(false, false, 0, 0.125, 0.25);
		Check(false, false, 90, 0.75, 0.125);
		Check(false, false, 180, 0.875, 0.75);
		Check(false, false, 270, 0.25, 0.875);
		Check(true, false, 0, 0.875, 0.25);
		Check(false, true, 0, 0.125, 0.75);
		Check(true, false, 90, 0.75, 0.875);

		// check the position of the first pixel
		void Check(bool isFlippedX, bool isFlippedY, double rotation, double expectedX, double expectedY)
		{
			var position = SyncViewMath.GetRelativePixelPosition(0, 0, imageSize, new(imageSize, Matrix.Identity, imageSize, isFlippedX, isFlippedY, rotation));
			Assert.That(position, Is.Not.Null);
			Assert.That(position.GetValueOrDefault().X, Is.EqualTo(expectedX).Within(0.0001), $"Incorrect X, flip X: {isFlippedX}, flip Y: {isFlippedY}, rotation: {rotation}.");
			Assert.That(position.GetValueOrDefault().Y, Is.EqualTo(expectedY).Within(0.0001), $"Incorrect Y, flip X: {isFlippedX}, flip Y: {isFlippedY}, rotation: {rotation}.");
		}
	}


	/// <summary>
	/// Test for selecting the pixel from its position, which gets the same pixel back in every orientation and in an image of the same size shown at another size.
	/// </summary>
	[Test]
	public void PixelPositionRoundTripTest()
	{
		// prepare transformations of an image displayed at 150x100, the last one has perspective
		var imageSize = new Size(300, 200);
		var displaySize = new Size(150, 100);
		(Matrix, Size)[] transformations =
		[
			(Matrix.Identity, displaySize),
			(Matrix.CreateTranslation(-30, -20), new Size(90, 60)),
			(Matrix.CreateTranslation(-75, -50) * Matrix.CreateRotation(0.1) * Matrix.CreateTranslation(45, 30), new Size(90, 60)),
			(new Matrix(1, 0, 0.0005, 0, 1, 0.0002, -30, -20, 1), new Size(90, 60)),
		];

		// check
		foreach (var (matrix, transformedSize) in transformations)
		{
			for (var orientationIndex = 0; orientationIndex < 16; ++orientationIndex)
			{
				var orientation = new SyncViewMath.DisplayedImageOrientation(displaySize, matrix, transformedSize, (orientationIndex & 1) != 0, (orientationIndex & 2) != 0, (orientationIndex >> 2) * 90);
				foreach (var pixel in new PixelPoint[] { new(150, 100), new(120, 90), new(171, 113) })
				{
					var position = SyncViewMath.GetRelativePixelPosition(pixel.X, pixel.Y, imageSize, orientation);
					Assert.That(position, Is.Not.Null);
					Assert.That(SyncViewMath.SelectPixel(position.GetValueOrDefault(), imageSize, orientation), Is.EqualTo(pixel), $"Incorrect pixel, orientation: {orientation}.");
				}
			}
		}

		// check the same image shown at another size, corners included
		var largeOrientation = new SyncViewMath.DisplayedImageOrientation(new Size(1234.5, 823), Matrix.Identity, new Size(1234.5, 823), false, false, 0);
		var smallOrientation = new SyncViewMath.DisplayedImageOrientation(displaySize, Matrix.Identity, displaySize, false, false, 0);
		foreach (var pixel in new PixelPoint[] { new(0, 0), new(299, 0), new(0, 199), new(299, 199), new(77, 131) })
		{
			var position = SyncViewMath.GetRelativePixelPosition(pixel.X, pixel.Y, imageSize, smallOrientation);
			Assert.That(position, Is.Not.Null);
			Assert.That(SyncViewMath.SelectPixel(position.GetValueOrDefault(), imageSize, largeOrientation), Is.EqualTo(pixel));
		}
	}


	/// <summary>
	/// Test for clamping the scale to the range of scale.
	/// </summary>
	[Test]
	public void ScaleRangeTest()
	{
		Assert.That(SelectScaleByVisualSize(1, new Size(10000, 10000), new Size(10, 10)), Is.EqualTo(Session.MinRenderedImageScale));
		Assert.That(SelectScaleByVisualSize(1, new Size(10, 10), new Size(10000, 10000)), Is.EqualTo(Session.MaxRenderedImageScale));
	}


	/// <summary>
	/// Test for selecting position of image from a relative centre, which matches the position by scrolling and is not limited to the viewport.
	/// </summary>
	[Test]
	public void ImagePositionTest()
	{
		// centre an image smaller than the viewport
		Assert.That(SyncViewMath.SelectImagePosition(new Vector(0.5, 0.5), new Size(100, 60), new Size(300, 200)), Is.EqualTo(new Point(100, 70)));

		// match the position by scrolling
		var imagePosition = new Point(20, 20);
		var imageSize = new Size(1000, 800);
		var viewportSize = new Size(300, 200);
		var relativeCenter = new Vector(0.4, 0.6);
		var offset = SyncViewMath.SelectScrollOffset(relativeCenter, imagePosition, imageSize, viewportSize, new Size(1040, 840));
		Assert.That(SyncViewMath.SelectImagePosition(relativeCenter, imageSize, viewportSize), Is.EqualTo(new Point(imagePosition.X - offset.X, imagePosition.Y - offset.Y)));

		// show the edge of image at the centre of the viewport
		Assert.That(SyncViewMath.SelectImagePosition(new Vector(0, 1), imageSize, viewportSize), Is.EqualTo(new Point(150, -700)));
	}


	/// <summary>
	/// Test for checking whether 2 images are in step or not, which ignores only the differences caused by rounding.
	/// </summary>
	[Test]
	public void InStepTest()
	{
		// same state
		var size = new Size(1000, 800);
		var center = new Vector(0.4, 0.6);
		Assert.That(IsInStep(size, center, size, center), Is.True);

		// same visual size in different aspect ratios
		Assert.That(IsInStep(size, center, new Size(1600, 500), center), Is.True);

		// difference of rounding
		Assert.That(IsInStep(size, center, size, new Vector(0.401, 0.599)), Is.True);
		Assert.That(IsInStep(size, center, new Size(1000.5, 800.4), center), Is.True);

		// different centre on each axis
		Assert.That(IsInStep(size, center, size, new Vector(0.41, 0.6)), Is.False);
		Assert.That(IsInStep(size, center, size, new Vector(0.4, 0.59)), Is.False);

		// different visual size
		Assert.That(IsInStep(size, center, new Size(1010, 808), center), Is.False);

		// invalid size
		Assert.That(IsInStep(size, center, new Size(), center), Is.False);
		Assert.That(IsInStep(new Size(), center, size, center), Is.False);
	}


	// Check whether 2 images are in step by their visual size or not.
	static bool IsInStep(Size displayedSize, Vector relativeCenter, Size otherDisplayedSize, Vector otherRelativeCenter) =>
		SyncViewMath.IsInStep(SyncViewMath.GetScaleRatio(SyncViewZoomMode.VisualSize, displayedSize, 1, otherDisplayedSize, 1), displayedSize, relativeCenter, otherRelativeCenter);


	/// <summary>
	/// Test for matching the pixel size of images of different resolutions, on screens of the same and different pixel densities.
	/// </summary>
	[Test]
	public void PixelSizeTest()
	{
		// same scale on the same screen regardless of the size of image
		var ratio = SyncViewMath.GetScaleRatio(SyncViewZoomMode.PixelSize, new Size(4000, 3000), 0.5, new Size(500, 900), 1.5);
		Assert.That(ratio, Is.EqualTo(3).Within(0.0001));
		Assert.That(SyncViewMath.SelectScale(0.5, ratio), Is.EqualTo(1.5).Within(0.0001), "The image should be shown at the scale of the leader.");

		// the leader is at 100% on a screen of 2x density, and the image is at 80% on a screen of 1x density
		ratio = SyncViewMath.GetScaleRatio(SyncViewZoomMode.PixelSize, new Size(400, 300), 0.8 / 1, new Size(400, 300), 1.0 / 2);
		Assert.That(SyncViewMath.SelectScale(0.8, ratio), Is.EqualTo(0.5).Within(0.0001), "The pixels should cover the same area of the screen.");

		// range of scale
		Assert.That(SyncViewMath.SelectScale(1, SyncViewMath.GetScaleRatio(SyncViewZoomMode.PixelSize, new Size(1, 1), 1, new Size(1, 1), 1000)), Is.EqualTo(Session.MaxRenderedImageScale));
		Assert.That(SyncViewMath.SelectScale(1, SyncViewMath.GetScaleRatio(SyncViewZoomMode.PixelSize, new Size(1, 1), 1, new Size(1, 1), 0.001)), Is.EqualTo(Session.MinRenderedImageScale));

		// invalid pixel size, the size of image is not used
		Assert.That(SyncViewMath.GetScaleRatio(SyncViewZoomMode.PixelSize, new Size(1, 1), double.NaN, new Size(1, 1), 1), Is.NaN);
		Assert.That(SyncViewMath.GetScaleRatio(SyncViewZoomMode.PixelSize, new Size(1, 1), 1, new Size(1, 1), 0), Is.NaN);
		Assert.That(SyncViewMath.GetScaleRatio(SyncViewZoomMode.PixelSize, new Size(1, 1), double.PositiveInfinity, new Size(1, 1), 1), Is.NaN);
		Assert.That(SyncViewMath.GetScaleRatio(SyncViewZoomMode.PixelSize, new Size(), 1, new Size(), 2), Is.EqualTo(2).Within(0.0001));

		// images of different sizes are in step by the pixel size only
		var size = new Size(1000, 800);
		var center = new Vector(0.4, 0.6);
		ratio = SyncViewMath.GetScaleRatio(SyncViewZoomMode.PixelSize, size, 0.5, new Size(2000, 1600), 0.5);
		Assert.That(SyncViewMath.IsInStep(ratio, size, center, center), Is.True);
		Assert.That(IsInStep(size, center, new Size(2000, 1600), center), Is.False);
		Assert.That(SyncViewMath.IsInStep(ratio, size, center, new Vector(0.5, 0.6)), Is.False, "The centre should be checked too.");
		Assert.That(SyncViewMath.IsInStep(double.NaN, size, center, center), Is.False);
	}


	/// <summary>
	/// Test for selecting scroll offset from a relative centre, and getting the same relative centre back.
	/// </summary>
	[Test]
	public void ScrollOffsetRoundTripTest()
	{
		// scroll
		var imagePosition = new Point(20, 20);
		var imageSize = new Size(1000, 800);
		var viewportSize = new Size(300, 200);
		var extentSize = new Size(1040, 840);
		var offset = SyncViewMath.SelectScrollOffset(new Vector(0.4, 0.6), imagePosition, imageSize, viewportSize, extentSize);
		Assert.That(offset, Is.EqualTo(new Vector(270, 400)));

		// get relative centre back
		var center = new Point(offset.X + viewportSize.Width / 2 - imagePosition.X, offset.Y + viewportSize.Height / 2 - imagePosition.Y);
		var relativeCenter = SyncViewMath.GetRelativeCenter(center, imageSize);
		Assert.That(relativeCenter, Is.Not.Null);
		var relativeCenterValue = relativeCenter.GetValueOrDefault();
		Assert.That(relativeCenterValue.X, Is.EqualTo(0.4).Within(0.0001));
		Assert.That(relativeCenterValue.Y, Is.EqualTo(0.6).Within(0.0001));
	}


	/// <summary>
	/// Test for clamping scroll offset into the content, and centring an image smaller than the viewport.
	/// </summary>
	[Test]
	public void ScrollOffsetRangeTest()
	{
		Assert.That(SyncViewMath.SelectScrollOffset(new Vector(0, 0), new Point(20, 20), new Size(1000, 800), new Size(300, 200), new Size(1040, 840)), Is.EqualTo(new Vector(0, 0)));
		Assert.That(SyncViewMath.SelectScrollOffset(new Vector(1, 1), new Point(20, 20), new Size(1000, 800), new Size(300, 200), new Size(1040, 840)), Is.EqualTo(new Vector(740, 640)));
		Assert.That(SyncViewMath.SelectScrollOffset(new Vector(0.9, 0.1), new Point(100, 50), new Size(100, 100), new Size(300, 200), new Size(300, 200)), Is.EqualTo(new Vector(0, 0)), "An image smaller than the viewport should stay centred by the layout.");
	}


	/// <summary>
	/// Test for selecting scale of images of the same aspect ratio, which are shown at the same visual size.
	/// </summary>
	[Test]
	public void SameAspectRatioTest()
	{
		var scale = SelectScaleByVisualSize(0.5, new Size(300, 200), new Size(600, 400));
		Assert.That(scale, Is.EqualTo(1).Within(0.0001));
		Assert.That(300 / 0.5 * scale, Is.EqualTo(600).Within(0.0001), "The image should be shown at the same width as the image of the leader.");
	}


	// Select the scale of an image to match the visual size of the leader.
	static double SelectScaleByVisualSize(double currentScale, Size displayedSize, Size leaderDisplayedSize) =>
		SyncViewMath.SelectScale(currentScale, SyncViewMath.GetScaleRatio(SyncViewZoomMode.VisualSize, displayedSize, double.NaN, leaderDisplayedSize, double.NaN));


	/// <summary>
	/// Test for selecting pixel at the edges, outside the image and with invalid sizes.
	/// </summary>
	[Test]
	public void SelectingPixelRangeTest()
	{
		// edges
		var size = new Size(100, 50);
		var orientation = new SyncViewMath.DisplayedImageOrientation(size, Matrix.Identity, size, false, false, 0);
		Assert.That(SyncViewMath.SelectPixel(new Vector(0, 0), size, orientation), Is.EqualTo(new PixelPoint(0, 0)));
		Assert.That(SyncViewMath.SelectPixel(new Vector(1, 1), size, orientation), Is.EqualTo(new PixelPoint(99, 49)), "The pixel should be inside the image.");

		// outside the image, which is in a larger transformed image
		orientation = new(size, Matrix.CreateTranslation(50, 25), new Size(200, 100), false, false, 0);
		Assert.That(SyncViewMath.SelectPixel(new Vector(0.1, 0.5), size, orientation), Is.Null, "There should be no pixel outside the image.");
		Assert.That(SyncViewMath.SelectPixel(new Vector(0.5, 0.5), size, orientation), Is.EqualTo(new PixelPoint(50, 25)));

		// invalid sizes
		orientation = new(new Size(0, 0), Matrix.Identity, new Size(0, 0), false, false, 0);
		Assert.That(SyncViewMath.SelectPixel(new Vector(0.5, 0.5), size, orientation), Is.Null);
		Assert.That(SyncViewMath.GetRelativePixelPosition(0, 0, size, orientation), Is.Null);
	}


	/// <summary>
	/// Test for leading back and forth, which returns to the original scales.
	/// </summary>
	[Test]
	public void SymmetryTest()
	{
		// sizes at scale 1
		var sizeA = new Size(400, 100);
		var sizeB = new Size(150, 300);
		var scaleA = 0.8;
		var scaleB = 1.7;

		// A leads B
		var displayedA = new Size(sizeA.Width * scaleA, sizeA.Height * scaleA);
		var newScaleB = SelectScaleByVisualSize(scaleB, new Size(sizeB.Width * scaleB, sizeB.Height * scaleB), displayedA);

		// B leads A
		var displayedB = new Size(sizeB.Width * newScaleB, sizeB.Height * newScaleB);
		var newScaleA = SelectScaleByVisualSize(scaleA, displayedA, displayedB);
		Assert.That(Math.Abs(newScaleA - scaleA), Is.LessThan(0.0001), "The scale of A should return to where it was.");
	}
}
