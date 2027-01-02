# Changes in PixelViewer 2027.0
 ---

## New Features
+ Added image formats:
    + `Bayer Pattern (10-bit, Packed)`
    + `Bayer Pattern (12-bit, Packed)`
    + `Bayer Pattern (14-bit, Packed)`
    + `YUV420 (8-bit, MIPI)`
    + `YUV420 (10-bit, MIPI)`
    + `YUV420 (Legacy 8-bit, MIPI)`
    + `YUV422 (10-bit, MIPI)`
+ Added support for specifying black and white levels of `L16` format.
+ Added support for specifying insets of each edge of image.
+ Added support for color pre-correction of RGB and ARGB formats.
+ Added warmth and tint adjustments.
+ Added auto brightness adjustment.
+ Added support for temporarily showing the image without filters by holding the button or `D` key.
+ Added support for selecting color space when saving image as `JPEG`, `PNG` or `TIFF` file.
+ Added `ProPhoto RGB` color space.
+ Added panel of files in the folder of the opened image.
+ Added Sync View to keep zoom and position of images in sync across windows.
+ Added support for duplicating a tab, and for moving or duplicating a tab to another window.
+ Added support for closing other tabs, tabs to the right or all tabs at once.
+ Added support for opening multiple files in separate windows.
+ Added support for showing color depth and dimensions of image on the status bar.

## Improvement
+ Improved the overall performance of the user interface.
+ Theme is now applied immediately without restarting windows.
+ Updated built-in fonts to newer versions.
+ Redesigned the rendering parameters panel.
+ Moved brightness and color adjustments into the new filter panel.
+ Improved the user experience of adjusting filter parameters.
+ Improved the user experience of full screen mode on macOS.
+ Added context menu of tabs on macOS.
+ The last directories used for opening and saving images are now remembered separately.
+ Improved the user experience of specifying color pre-correction.
+ Improved the accuracy of color pre-correction.
+ Improved the quality of applying brightness, contrast, highlight and shadow adjustments.
+ Improved the strength of vibrance adjustment and its protection of skin tones.
+ Auto color adjustment now adjusts warmth, tint and vibrance.

## Behavior Changes
+ Color pre-correction defined by an image file (such as DNG) is no longer kept after opening another file.
+ Color pre-correction of the current profile is applied again when opening a file, or when selecting a format which does not support it.
+ Automatic evaluation of image dimensions is no longer available when using the profile from the image file.
+ Image is now automatically fitted to the viewport after opening a file. This can be turned off in the application options to keep the current behavior.
+ Flipping horizontally or vertically is now applied to the image as it is displayed, including its rotation.
+ Removed the options of brightness and contrast adjustment functions.

## Bug Fixing
+ Fixed the incorrect colors of camera raw images saved as `JPEG`, `PNG` or `TIFF` file.
+ Fixed the `Treat as Linear Color Space` option having no effect when the color space of image is same as the one of screen.
+ Fixed image not being shown when color space conversion is performed before applying filters but is not needed.
+ Fixed colors of image not being updated after the color space of screen changes.
+ Fixed small changes of color pre-correction being ignored.
+ Fixed image dimensions not being evaluated from file name when its path contains a long number such as a timestamp.
+ Fixed color gamut being drawn outside of the xy chromaticity diagram.
+ Fixed menu bar not being updated after changing language on macOS.
+ Minor bug fixing.