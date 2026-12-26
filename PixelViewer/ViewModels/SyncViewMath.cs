using Avalonia;
using System;

namespace Carina.PixelViewer.ViewModels;

/// <summary>
/// Math of Sync View, which shows images of different sizes at the same visual size or pixel size and with the same relative point at the centre of the viewport.
/// </summary>
static class SyncViewMath
{
	/// <summary>
	/// How an image is displayed, which is transformed, flipped, then rotated.
	/// </summary>
	/// <param name="ImageDisplaySize">Size of the image to be displayed, before the transformation.</param>
	/// <param name="TransformationMatrix">Matrix which maps the image of <paramref name="ImageDisplaySize"/> into the area of <paramref name="TransformedImageDisplaySize"/>.</param>
	/// <param name="TransformedImageDisplaySize">Size of the transformed image, before rotation.</param>
	/// <param name="IsFlippedX">Whether the transformed image is flipped horizontally or not.</param>
	/// <param name="IsFlippedY">Whether the transformed image is flipped vertically or not.</param>
	/// <param name="Rotation">Clockwise rotation in degrees, which is a multiple of 90.</param>
	public readonly record struct DisplayedImageOrientation(Size ImageDisplaySize, Matrix TransformationMatrix, Size TransformedImageDisplaySize, bool IsFlippedX, bool IsFlippedY, double Rotation);


	// Constants.
	const double MaxInStepCenterDistance = 2;
	const double MaxInStepScaleDifference = 0.002;
	const double MaxRelativePositionOvershoot = 0.0001;


	/// <summary>
	/// Get the point of the displayed image at the centre of the viewport, as fractions of the displayed image.
	/// </summary>
	/// <param name="viewportCenterInImage">Centre of the viewport in coordinates of the displayed image.</param>
	/// <param name="displayedImageSize">Size of the displayed image.</param>
	/// <returns>The relative centre in [0, 1], or Null if the size of the image is invalid.</returns>
	public static Vector? GetRelativeCenter(Point viewportCenterInImage, Size displayedImageSize)
	{
		if (!IsValidSize(displayedImageSize))
			return null;
		return new Vector(
			Math.Clamp(viewportCenterInImage.X / displayedImageSize.Width, 0, 1),
			Math.Clamp(viewportCenterInImage.Y / displayedImageSize.Height, 0, 1));
	}


	/// <summary>
	/// Get the position of the centre of given pixel in the image as it is displayed, after the transformation, flipping and rotation.
	/// </summary>
	/// <param name="x">Horizontal position of the pixel.</param>
	/// <param name="y">Vertical position of the pixel.</param>
	/// <param name="imageSize">Size of the image in pixels.</param>
	/// <param name="orientation">How the image is displayed.</param>
	/// <returns>The position in [0, 1] as fractions of the displayed image, or Null if any size is invalid.</returns>
	/// <remarks>The centre of the pixel is used to select exactly the same pixel of an image of the same size regardless of rounding.</remarks>
	public static Vector? GetRelativePixelPosition(int x, int y, Size imageSize, DisplayedImageOrientation orientation)
	{
		// check parameters
		if (!IsValidSize(imageSize) || !IsValidSize(orientation.ImageDisplaySize) || !IsValidSize(orientation.TransformedImageDisplaySize))
			return null;

		// apply the transformation
		var position = new Point(
			(x + 0.5) / imageSize.Width * orientation.ImageDisplaySize.Width,
			(y + 0.5) / imageSize.Height * orientation.ImageDisplaySize.Height).Transform(orientation.TransformationMatrix);
		var relativeX = position.X / orientation.TransformedImageDisplaySize.Width;
		var relativeY = position.Y / orientation.TransformedImageDisplaySize.Height;
		if (!double.IsFinite(relativeX) || !double.IsFinite(relativeY))
			return null;

		// flip
		if (orientation.IsFlippedX)
			relativeX = 1 - relativeX;
		if (orientation.IsFlippedY)
			relativeY = 1 - relativeY;

		// rotate clockwise
		var (rotatedX, rotatedY) = ((int)(orientation.Rotation + 0.5) % 360) switch
		{
			90 => (1 - relativeY, relativeX),
			180 => (1 - relativeX, 1 - relativeY),
			270 => (relativeY, 1 - relativeX),
			_ => (relativeX, relativeY),
		};
		return new Vector(Math.Clamp(rotatedX, 0, 1), Math.Clamp(rotatedY, 0, 1));
	}


	/// <summary>
	/// Get the ratio to scale an image by to match the zoom of the image of the leader.
	/// </summary>
	/// <param name="zoomMode">Mode of matching the zoom.</param>
	/// <param name="displayedSize">Displayed size of the image.</param>
	/// <param name="displayedPixelSize">Displayed size of a pixel of the image.</param>
	/// <param name="leaderDisplayedSize">Displayed size of the image of the leader.</param>
	/// <param name="leaderDisplayedPixelSize">Displayed size of a pixel of the image of the leader.</param>
	/// <returns>The ratio, or <see cref="double.NaN"/> if any size used by the mode is invalid.</returns>
	/// <remarks>The ratio to match the visual size is the geometric mean of the ratios of 2 axes, so that both images cover the same area.</remarks>
	public static double GetScaleRatio(SyncViewZoomMode zoomMode, Size displayedSize, double displayedPixelSize, Size leaderDisplayedSize, double leaderDisplayedPixelSize) => zoomMode switch
	{
		SyncViewZoomMode.PixelSize => IsValidLength(displayedPixelSize) && IsValidLength(leaderDisplayedPixelSize)
			? leaderDisplayedPixelSize / displayedPixelSize
			: double.NaN,
		_ => IsValidSize(displayedSize) && IsValidSize(leaderDisplayedSize)
			? Math.Sqrt((leaderDisplayedSize.Width / displayedSize.Width) * (leaderDisplayedSize.Height / displayedSize.Height))
			: double.NaN,
	};


	/// <summary>
	/// Check whether the zoom of an image matches another image and it is shown with the same relative point at the centre of the viewport or not, regardless of the differences caused by rounding of layout.
	/// </summary>
	/// <param name="scaleRatio">Ratio got by <see cref="GetScaleRatio"/> to scale the image by to match the zoom of another image.</param>
	/// <param name="displayedImageSize">Size of the displayed image.</param>
	/// <param name="relativeCenter">Relative centre of the image.</param>
	/// <param name="otherRelativeCenter">Relative centre of another image.</param>
	/// <returns>True if both images are in step, False if they are not or the ratio or the size is invalid.</returns>
	/// <remarks>The ratio is not limited to the range of scale, so that an image which could not be zoomed as far as another image is not in step.</remarks>
	public static bool IsInStep(double scaleRatio, Size displayedImageSize, Vector relativeCenter, Vector otherRelativeCenter)
	{
		// check zoom
		if (!double.IsFinite(scaleRatio) || !IsValidSize(displayedImageSize) || Math.Abs(scaleRatio - 1) > MaxInStepScaleDifference)
			return false;

		// check centre
		return Math.Abs(relativeCenter.X - otherRelativeCenter.X) * displayedImageSize.Width <= MaxInStepCenterDistance
		       && Math.Abs(relativeCenter.Y - otherRelativeCenter.Y) * displayedImageSize.Height <= MaxInStepCenterDistance;
	}


	// Check whether given length can be used for calculation or not.
	static bool IsValidLength(double length) =>
		double.IsFinite(length) && length > 0;


	// Check whether given size can be used for calculation or not.
	static bool IsValidSize(Size size) =>
		IsValidLength(size.Width) && IsValidLength(size.Height);


	/// <summary>
	/// Select the position of an image to show given relative point of it at the centre of the viewport.
	/// </summary>
	/// <param name="relativeCenter">Relative point of the displayed image, as fractions of the displayed image.</param>
	/// <param name="displayedImageSize">Size of the displayed image.</param>
	/// <param name="viewportSize">Size of the viewport.</param>
	/// <returns>The position of the displayed image relative to the viewport, which is not limited to the viewport.</returns>
	public static Point SelectImagePosition(Vector relativeCenter, Size displayedImageSize, Size viewportSize) =>
		new(viewportSize.Width / 2 - displayedImageSize.Width * relativeCenter.X, viewportSize.Height / 2 - displayedImageSize.Height * relativeCenter.Y);


	/// <summary>
	/// Select the pixel at given position of the image as it is displayed, which is the inverse of <see cref="GetRelativePixelPosition"/>.
	/// </summary>
	/// <param name="relativePosition">Position as fractions of the displayed image.</param>
	/// <param name="imageSize">Size of the image in pixels.</param>
	/// <param name="orientation">How the image is displayed.</param>
	/// <returns>The position of the pixel, or Null if there is no pixel at the position or any size is invalid.</returns>
	public static PixelPoint? SelectPixel(Vector relativePosition, Size imageSize, DisplayedImageOrientation orientation)
	{
		// check parameters
		if (!IsValidSize(imageSize)
		    || !IsValidSize(orientation.ImageDisplaySize)
		    || !IsValidSize(orientation.TransformedImageDisplaySize)
		    || !orientation.TransformationMatrix.TryInvert(out var invertedMatrix))
		{
			return null;
		}

		// rotate back
		var (relativeX, relativeY) = ((int)(orientation.Rotation + 0.5) % 360) switch
		{
			90 => (relativePosition.Y, 1 - relativePosition.X),
			180 => (1 - relativePosition.X, 1 - relativePosition.Y),
			270 => (1 - relativePosition.Y, relativePosition.X),
			_ => (relativePosition.X, relativePosition.Y),
		};

		// flip back
		if (orientation.IsFlippedX)
			relativeX = 1 - relativeX;
		if (orientation.IsFlippedY)
			relativeY = 1 - relativeY;

		// revert the transformation, the position may be outside the image if the whole transformed image is displayed
		var position = new Point(
			relativeX * orientation.TransformedImageDisplaySize.Width,
			relativeY * orientation.TransformedImageDisplaySize.Height).Transform(invertedMatrix);
		relativeX = position.X / orientation.ImageDisplaySize.Width;
		relativeY = position.Y / orientation.ImageDisplaySize.Height;
		if (!IsInImage(relativeX) || !IsInImage(relativeY))
			return null;

		// select pixel
		return new PixelPoint(
			Math.Clamp((int)(relativeX * imageSize.Width), 0, Math.Max(0, (int)imageSize.Width - 1)),
			Math.Clamp((int)(relativeY * imageSize.Height), 0, Math.Max(0, (int)imageSize.Height - 1)));

		// check whether given relative position is inside the image or not, regardless of rounding
		static bool IsInImage(double value) =>
			value is >= -MaxRelativePositionOvershoot and <= 1 + MaxRelativePositionOvershoot;
	}


	/// <summary>
	/// Select the scale of an image to match the zoom of the image of the leader.
	/// </summary>
	/// <param name="currentScale">Current scale of the image.</param>
	/// <param name="scaleRatio">Ratio got by <see cref="GetScaleRatio"/> to scale the image by.</param>
	/// <returns>The scale, clamped to the range of scale, or <see cref="double.NaN"/> if the scale or the ratio is invalid.</returns>
	/// <remarks>The displayed size is proportional to the scale, so the scale is selected relative to the current one.</remarks>
	public static double SelectScale(double currentScale, double scaleRatio) =>
		IsValidLength(currentScale) && IsValidLength(scaleRatio)
			? Math.Clamp(currentScale * scaleRatio, Session.MinRenderedImageScale, Session.MaxRenderedImageScale)
			: double.NaN;


	/// <summary>
	/// Select the offset of scroll viewer to show given relative point of the displayed image at the centre of the viewport.
	/// </summary>
	/// <param name="relativeCenter">Relative point of the displayed image, as fractions of the displayed image.</param>
	/// <param name="imagePosition">Position of the displayed image in the content of scroll viewer.</param>
	/// <param name="displayedImageSize">Size of the displayed image.</param>
	/// <param name="viewportSize">Size of the viewport of scroll viewer.</param>
	/// <param name="extentSize">Size of the content of scroll viewer.</param>
	/// <returns>The offset, which keeps the viewport inside the content.</returns>
	public static Vector SelectScrollOffset(Vector relativeCenter, Point imagePosition, Size displayedImageSize, Size viewportSize, Size extentSize)
	{
		var offsetX = imagePosition.X + displayedImageSize.Width * relativeCenter.X - viewportSize.Width / 2;
		var offsetY = imagePosition.Y + displayedImageSize.Height * relativeCenter.Y - viewportSize.Height / 2;
		return new Vector(
			Math.Clamp(offsetX, 0, Math.Max(0, extentSize.Width - viewportSize.Width)),
			Math.Clamp(offsetY, 0, Math.Max(0, extentSize.Height - viewportSize.Height)));
	}
}
