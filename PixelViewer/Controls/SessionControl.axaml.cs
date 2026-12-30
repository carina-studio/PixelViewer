using ASControls = CarinaStudio.AppSuite.Controls;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.ImageRenderers;
using Carina.PixelViewer.Media.Profiles;
using Carina.PixelViewer.ViewModels;
using CarinaStudio;
using CarinaStudio.AppSuite;
using CarinaStudio.AppSuite.Input;
using CarinaStudio.Collections;
using CarinaStudio.Configuration;
using CarinaStudio.Controls;
using CarinaStudio.Input;
using CarinaStudio.Threading;
using CarinaStudio.Windows.Input;
using Cursor = Avalonia.Input.Cursor;
using Key = Avalonia.Input.Key;
using KeyEventArgs = Avalonia.Input.KeyEventArgs;
using Microsoft.Extensions.Logging;
using MouseButton = Avalonia.Input.MouseButton;
using PathEqualityComparer = CarinaStudio.IO.PathEqualityComparer;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

// ReSharper disable PrivateFieldCanBeConvertedToLocalVariable

namespace Carina.PixelViewer.Controls;

/// <summary>
/// <see cref="Control"/>(View) of <see cref="Session"/>.
/// </summary>
partial class SessionControl : UserControl<IAppSuiteApplication>
{
	/// <summary>
	/// Maximum value of RGB gain.
	/// </summary>
	public static readonly double MaxRgbGain = ImageRenderingOptions.MaxRgbGain;
	/// <summary>
	/// Minimum value of RGB gain.
	/// </summary>
	public static readonly double MinRgbGain = ImageRenderingOptions.MinRgbGain;


	/// <summary>
	/// <see cref="IValueConverter"/> which maps boolean to opacity of label of image format category.
	/// </summary>
	public static readonly IValueConverter BooleanToImageFormatCategoryLabelOpacityConverter = new FuncValueConverter<bool, double>(isEnabled => 
		isEnabled
			? 1.0
			: IAppSuiteApplication.CurrentOrNull?.FindResourceOrDefault("Double/SessionControl.ImageFormatCategoryLabel.Opacity.Disabled", 0.5) ?? 0.5);

	// Constants.
	const int BrightnessAdjustmentGroup = 1;
	const int ColorAdjustmentGroup = 2;
	const int ContrastAdjustmentGroup = 3;
	const int HidePanelsByImageViewerSizeDelay = 500;
	const int ShowProgressBarDelay = 100;
	const int ShowProgressBarDelayForFiltering = 500;
	const int StopUsingSmallRenderedImageDelay = 800;
	const int StopUsingSmallRenderedImageDelayFast = 500;


	// Static fields.
	static readonly StyledProperty<bool> CanShowProgressBarProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(CanShowProgressBar));
	static readonly StyledProperty<IImage?> EffectiveRenderedImageProperty = AvaloniaProperty.Register<SessionControl, IImage?>(nameof(EffectiveRenderedImage));
	static readonly StyledProperty<BitmapInterpolationMode> EffectiveRenderedImageInterpolationModeProperty = AvaloniaProperty.Register<SessionControl, BitmapInterpolationMode>(nameof(EffectiveRenderedImageInterpolationMode), BitmapInterpolationMode.None);
	static readonly StyledProperty<bool> HideImageViewerScrollBarsAutomaticallyProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(HideImageViewerScrollBarsAutomatically), true);
	static readonly Dictionary<int, Cursor> ImageDraggingCursors = new();
	static readonly SettingKey<bool> IsBrightnessFilterParamsExpandedKey = new("SessionControl.IsBrightnessFilterParamsExpanded", true);
	static readonly SettingKey<bool> IsColorFilterParamsExpandedKey = new("SessionControl.IsColorFilterParamsExpanded", true);
	static readonly SettingKey<bool> IsColorParamsExpandedKey = new("SessionControl.IsColorParamsExpanded", true);
	static readonly SettingKey<bool> IsDimensionsParamsExpandedKey = new("SessionControl.IsDimensionsParamsExpanded", true);
	static readonly SettingKey<bool> IsFormatParamsExpandedKey = new("SessionControl.IsFormatParamsExpanded", true);
	static readonly StyledProperty<bool> IsImageViewerScrollableProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(IsImageViewerScrollable));
	static readonly SettingKey<bool> IsPlane1ParamsExpandedKey = new("SessionControl.IsPlane1ParamsExpanded", true);
	static readonly SettingKey<bool> IsPlane2ParamsExpandedKey = new("SessionControl.IsPlane2ParamsExpanded", true);
	static readonly SettingKey<bool> IsPlane3ParamsExpandedKey = new("SessionControl.IsPlane3ParamsExpanded", true);
	static readonly StyledProperty<bool> IsPointerOverImageProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(IsPointerOverImage));
	static readonly StyledProperty<bool> IsPointerPressedOnImageProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(IsPointerPressedOnImage));
	static readonly SettingKey<string> LastOpenedSourceFileDirectoryKey = new("SessionControl.LastOpenedSourceFileDirectory", "");
	static readonly SettingKey<string> LastSavedImageDirectoryKey = new("SessionControl.LastSavedImageDirectory", "");
	static readonly StyledProperty<Point> PointerPositionOnImageControlProperty = AvaloniaProperty.Register<SessionControl, Point>(nameof(PointerPositionOnImageControl));
	static readonly StyledProperty<string> SelectedImageDisplayPixelArgbStringProperty = AvaloniaProperty.Register<SessionControl, string>(nameof(SelectedImageDisplayPixelArgbString), "");
	static readonly StyledProperty<Rect> SelectedImageDisplayPixelBoundsProperty = AvaloniaProperty.Register<SessionControl, Rect>(nameof(SelectedImageDisplayPixelBounds));
	static readonly StyledProperty<bool> ShowProcessInfoProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(ShowProcessInfo));
	static readonly StyledProperty<bool> ShowSelectedRenderedImagePixelArgbColorProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(ShowSelectedRenderedImagePixelArgbColor));
	static readonly StyledProperty<bool> ShowSelectedRenderedImagePixelLabColorProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(ShowSelectedRenderedImagePixelLabColor));
	static readonly StyledProperty<bool> ShowSelectedRenderedImagePixelXyzColorProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(ShowSelectedRenderedImagePixelXyzColor));
	static readonly StyledProperty<StatusBarState> StatusBarStateProperty = AvaloniaProperty.Register<SessionControl, StatusBarState>(nameof(StatusBarState), StatusBarState.None);


	// Fields.
	readonly ContextMenu alignToIntegerMenu;
	Avalonia.Controls.Window? attachedWindow;
	readonly Panel bottomPanelContainer;
	readonly RowDefinition bottomPanelGridRow;
	readonly ObservableCommandState<Session.SourceFileParam> canOpenSourceFile = new();
	readonly ObservableCommandState<string> canSaveAsNewProfile = new();
	readonly ObservableCommandState<Session.ImageSavingParams> canSaveFilteredImage = new();
	readonly ObservableCommandState<Session.ImageSavingParams> canSaveRenderedImage = new();
	readonly ForwardedObservableBoolean canSaveImage;
	readonly ForwardedObservableBoolean canSaveOrSaveAsNewProfile;
	readonly ObservableCommandState<object?> canSaveProfile = new();
	readonly MutableObservableValue<bool> canShowEvaluateImageDimensionsMenu = new();
	readonly ComboBox colorSpaceComboBox;
	readonly ToggleButton evaluateImageDimensionsButton;
	readonly ContextMenu evaluateImageDimensionsMenu;
	readonly ToggleButton fileActionsButton;
	readonly ContextMenu fileActionsMenu;
	readonly Control filterPanel;
	readonly ToggleButton framePlaybackOptionsButton;
	readonly Popup framePlaybackOptionsPopup;
	// Pivot point in scrollviewer coords supplied by the active gesture handler (cursor for trackpad, focal point for pinch).
	Vector? gesturePivotInViewport;
	readonly ScheduledAction hidePanelsByImageViewerSizeAction;
	readonly ToggleButton histogramsButton;
	readonly ColumnDefinition histogramsPanelColumn;
	readonly Image image;
	readonly Panel imageContainerBorder;
	StandardCursorType imageCursorType = StandardCursorType.Arrow;
	Vector? imagePointerPressedContentPosition;
	readonly ComboBox imageRendererComboBox;
	readonly ScrollViewer imageScrollViewer;
	readonly Thickness imageScrollViewerPadding;
	readonly Control imageViewerGrid;
	ASControls.Notification? insufficientMemoryForRenderedImagesNotification;
	bool isFirstImageViewerBoundsChanged = true;
	bool isShowingUnfilteredImageByButton;
	bool isShowingUnfilteredImageByKey;
	// True while a gesture handler (pinch / trackpad magnify) is driving the current zoom.
	// Read by OnSessionPropertyChanged to choose the pivot source and skip its own pivot capture/clear.
	bool isZoomingByGesture;
	bool keepHistogramsVisible;
	bool keepSidePanelVisible;
	PointerEventArgs? latestPointerEventArgsOnImage;
	readonly double minImageViewerSizeToHidePanels;
	readonly ToggleButton otherActionsButton;
	readonly ContextMenu otherActionsMenu;
	// Image scale at the start of the current pinch gesture; non-null indicates a pinch is in progress.
	double? pinchInitialScale;
	readonly HashSet<Key> pressedKeys = new();
	// Centre of viewport kept by the session, as a fraction of the content extent, to be shown again whenever the image is laid out larger than the viewport until user moves the view.
	Vector? pendingImageViewportCenter;
	readonly Control renderingParamsPanel;
	readonly ScrollViewer renderingParamsPanelScrollViewer;
	readonly ScheduledAction showProgressBarAction;
	readonly ToggleButton showUnfilteredImageButton;
	readonly ColumnDefinition sidePanelColumn;
	readonly ScheduledAction stopUsingSmallRenderedImageAction;
	Vector? targetImageViewportCenter;
	// Pivot expressed as a fraction of the scrollviewer's content extent — the content point
	// to keep anchored at targetImageViewportPivotAnchor as layout changes during a zoom.
	Vector? targetImageViewportPivot;
	// Viewport position (fraction 0-1) where targetImageViewportPivot should land after layout.
	// Together they define ScrollImageScrollViewer(content=pivot, viewport=anchor) — single-shot precise pivot zoom.
	Vector? targetImageViewportPivotAnchor;
	readonly ScheduledAction updateEffectiveRenderedImageAction;
	readonly ScheduledAction updateEffectiveRenderedImageIntModeAction;
	readonly ScheduledAction updateImageCursorAction;
	readonly ScheduledAction updateImageViewerScrollBarsAction;
	readonly ScheduledAction updateIsImageViewerScrollableAction;
	readonly ScheduledAction updateSelectedImageDisplayPixelArgbStringAction;
	readonly ScheduledAction updateSelectedImageDisplayPixelBoundsAction;
	readonly ScheduledAction updateStatusBarStateAction;
	bool useSmallRenderedImage;
	readonly ComboBox yuvToBgraConverterComboBox;


	/// <summary>
	/// Initialize new <see cref="SessionControl"/> instance.
	/// </summary>
	public SessionControl()
	{
		// create command state observables
		this.canSaveImage = new(ForwardedObservableBoolean.CombinationMode.Or,
			false,
			this.canSaveFilteredImage,
			this.canSaveRenderedImage);
		this.canSaveOrSaveAsNewProfile = new(ForwardedObservableBoolean.CombinationMode.Or,
			false,
			this.canSaveAsNewProfile,
			this.canSaveProfile);

		// create commands
		this.DecreaseSliderValueCommand = new Command<Slider>(this.DecreaseSliderValue);
		this.IncreaseSliderValueCommand = new Command<Slider>(this.IncreaseSliderValue);
		this.OpenSourceFileCommand = new Command(this.OpenSourceFile, this.canOpenSourceFile);
		this.SaveAsNewProfileCommand = new Command(this.SaveAsNewProfile, this.canSaveAsNewProfile);
		this.SaveImageCommand = new Command(this.SaveImage, this.canSaveImage);
		this.SaveOrSaveAsNewProfileCommand = new Command(this.SaveOrSaveAsNewProfile, this.canSaveOrSaveAsNewProfile);
		this.SetFramePlaybackRateCommand = new Command<int>(this.SetFramePlaybackRate);
		this.ShowEvaluateImageDimensionsMenuCommand = new Command(() =>
		{
			if (this.evaluateImageDimensionsMenu == null)
				return;
			if (this.evaluateImageDimensionsMenu.PlacementTarget is null)
			{
				this.evaluateImageDimensionsMenu.Bind(MinWidthProperty, new Binding { Path = $"{nameof(Bounds)}.{nameof(Size.Width)}", Source = this.evaluateImageDimensionsButton });
				this.evaluateImageDimensionsMenu.PlacementTarget = this.evaluateImageDimensionsButton;
			}
			this.evaluateImageDimensionsMenu.Open(this.evaluateImageDimensionsButton);
		}, this.canShowEvaluateImageDimensionsMenu);

		// load layout
		AvaloniaXamlLoader.Load(this);

		// setup controls
		void SetupFilterParamsSlider(string name, int group)
		{
			var doubleClickedHandler = group switch
			{
				BrightnessAdjustmentGroup => (Action<Control>)this.OnDoubleClickedOnBrightnessAdjustmentUI,
				ColorAdjustmentGroup => this.OnDoubleClickedOnColorAdjustmentUI,
				ContrastAdjustmentGroup => this.OnDoubleClickedOnContrastAdjustmentUI,
				_ => throw new ArgumentException(),
			};
			this.Get<Slider>($"{name}Slider").Also(it =>
			{
				// move by the same step as the buttons beside the slider when pressing arrow keys
				it.SmallChange = it.TickFrequency;

				// reset value when double clicking on thumb
				it.TemplateApplied += (_, e) =>
				{
					e.NameScope.Find<Track>("PART_Track")?.Thumb?.Let(thumb =>
					{
						var doubleTappedWatch = new Stopwatch();
						thumb.DoubleTapped += (_, _) =>
						{
							doubleTappedWatch.Start();
						};
						thumb.AddHandler(PointerReleasedEvent, (_, e) =>
						{
							if (e.InitialPressMouseButton == MouseButton.Left
							    && doubleTappedWatch.IsRunning)
							{
								if (doubleTappedWatch.ElapsedMilliseconds <= 300)
									doubleClickedHandler(it);
								doubleTappedWatch.Reset();
							}
						}, RoutingStrategies.Tunnel);
					});
				};
			});
		}
		void SetupPressAndHoldButton(string name, Action<Session, bool> setPressed)
		{
			this.Get<ToggleButton>(name).Also(it =>
			{
				// press only while the button is being pressed
				it.AddHandler(PointerPressedEvent, (_, e) =>
				{
					if (e.GetCurrentPoint(it).Properties.IsLeftButtonPressed && this.DataContext is Session session)
						setPressed(session, true);
				}, RoutingStrategies.Tunnel);

				// release after the toggling by clicking, or when the pointer is released elsewhere
				it.AddHandler(PointerReleasedEvent, (_, _) => Release(), RoutingStrategies.Bubble, true);
				it.PointerCaptureLost += (_, _) => Release();

				// press only while Enter or Space is being pressed, instead of toggling the button
				it.AddHandler(KeyDownEvent, (_, e) =>
				{
					if (e.Key is not (Key.Enter or Key.Space))
						return;
					e.Handled = true;
					if (this.DataContext is Session session)
						setPressed(session, true);
				}, RoutingStrategies.Tunnel);
				it.AddHandler(KeyUpEvent, (_, e) =>
				{
					if (e.Key is not (Key.Enter or Key.Space))
						return;
					e.Handled = true;
					Release();
				}, RoutingStrategies.Tunnel);
				it.LostFocus += (_, _) => Release();

				// release
				void Release()
				{
					if (this.DataContext is Session session)
						setPressed(session, false);
				}
			});
		}
		void ScrollSidePanelExpanderIntoView(Expander expander)
		{
			// check state
			if (!expander.IsExpanded || expander.FindAncestorOfType<ScrollViewer>() is not { } scrollViewer)
				return;

			// scroll after getting the expanded size
			expander.UpdateLayout();
			ASControls.ScrollViewerExtensions.SmoothScrollIntoView(scrollViewer, expander, scrollToCenter: false);
		}
		void SetupSidePanelExpander(string name, SettingKey<bool> isExpandedKey)
		{
			this.Get<Expander>(name).Also(it =>
			{
				it.IsExpanded = this.PersistentState.GetValueOrDefault(isExpandedKey);
				it.GetObservable(Expander.IsExpandedProperty).Subscribe(isExpanded =>
				{
					// save state
					this.PersistentState.SetValue(isExpandedKey, isExpanded);

					// scroll the whole expander into view
					if (isExpanded)
						this.SynchronizationContext.Post(() => ScrollSidePanelExpanderIntoView(it));
				}, skipOnNextDuringSubscription: true);
			});
		}
		SetupFilterParamsSlider("blueColorAdjustment", ColorAdjustmentGroup);
		this.blinkComparisonButton = this.Get<ToggleButton>(nameof(blinkComparisonButton));
		SetupPressAndHoldButton(nameof(blinkComparisonButton), (_, isPressed) =>
		{
			// update state
			this.isBlinkComparingByButton = isPressed;
			this.UpdateBlinkComparison();

			// clicking the button has toggled it, which has to be checked only while the image of another window is shown
			this.blinkComparisonButton.SetCurrentValue(ToggleButton.IsCheckedProperty, this.BlinkComparisonSource is not null);
		});
		this.blinkComparisonImage = this.Get<Image>(nameof(blinkComparisonImage));
		this.blinkComparisonImageContainer = this.Get<Control>(nameof(blinkComparisonImageContainer));
		this.bottomPanelContainer = this.Get<Panel>(nameof(bottomPanelContainer));
		this.bottomPanelGridRow = this.Get<Grid>("workingAreaGrid").RowDefinitions[Grid.GetRow(this.bottomPanelContainer)];
		SetupFilterParamsSlider("brightnessAdjustment", BrightnessAdjustmentGroup);
		SetupSidePanelExpander("brightnessFilterParamsExpander", IsBrightnessFilterParamsExpandedKey);
		this.alignToIntegerMenu = ((ContextMenu)this.Resources[nameof(alignToIntegerMenu)].AsNonNull()).Also(it =>
		{
			it.Closed += (_, _) => this.SynchronizationContext.Post(() =>
			{
				if (it.PlacementTarget is ToggleButton toggleButton)
				{
					toggleButton.IsChecked = false;
					(toggleButton.Tag as Control)?.Focus();
				}
			});
			it.Opened += (_, _) => this.SynchronizationContext.Post(() =>
			{
				if (it.PlacementTarget is ToggleButton toggleButton)
					toggleButton.IsChecked = true;
			});
		});
		SetupSidePanelExpander("colorFilterParamsExpander", IsColorFilterParamsExpandedKey);
		SetupSidePanelExpander("colorParamsExpander", IsColorParamsExpandedKey);
		this.colorSpaceComboBox = this.Get<ComboBox>(nameof(colorSpaceComboBox));
		SetupFilterParamsSlider("contrastAdjustment", ContrastAdjustmentGroup);
		SetupSidePanelExpander("dimensionsParamsExpander", IsDimensionsParamsExpandedKey);
		this.directoryFileActionsMenu = ((ContextMenu)this.Resources[nameof(directoryFileActionsMenu)].AsNonNull()).Also(it =>
			it.Closed += this.OnDirectoryFileActionsMenuClosed);
		this.directoryFileListBox = this.Get<ListBox>(nameof(directoryFileListBox)).Also(it =>
		{
			it.AddHandler(KeyDownEvent, this.OnDirectoryFileListBoxKeyDown, RoutingStrategies.Tunnel);
			it.AddHandler(KeyUpEvent, this.OnDirectoryFileListBoxKeyUp, RoutingStrategies.Tunnel);
			it.AddHandler(PointerMovedEvent, this.OnDirectoryFileListBoxPointerMoved, RoutingStrategies.Tunnel);
			it.AddHandler(PointerPressedEvent, this.OnDirectoryFileListBoxPointerPressed, RoutingStrategies.Tunnel);
			it.AddHandler(PointerReleasedEvent, this.OnDirectoryFileListBoxPointerReleased, RoutingStrategies.Tunnel);
			it.GetObservable(IsKeyboardFocusWithinProperty).Subscribe(this.OnDirectoryFileListBoxFocusWithinChanged, skipOnNextDuringSubscription: true);
		});
		this.directoryFileListPanel = this.Get<Control>(nameof(directoryFileListPanel));
		this.directoryFileSortingButton = this.Get<ToggleButton>(nameof(directoryFileSortingButton));
		this.directoryFileSortingMenu = ((ContextMenu)this.Resources[nameof(directoryFileSortingMenu)].AsNonNull()).Also(it =>
		{
			it.Closed += (_, _) => this.SynchronizationContext.Post(() => this.directoryFileSortingButton.IsChecked = false);
			it.Opened += (_, _) => this.SynchronizationContext.Post(() => this.directoryFileSortingButton.IsChecked = true);
		});
		this.evaluateImageDimensionsButton = this.Get<ToggleButton>(nameof(this.evaluateImageDimensionsButton));
		this.evaluateImageDimensionsMenu = ((ContextMenu)this.Resources[nameof(evaluateImageDimensionsMenu)].AsNonNull()).Also(it =>
		{
			it.Closed += (_, _) => this.SynchronizationContext.Post(() => this.evaluateImageDimensionsButton.IsChecked = false);
			it.Opened += (_, _) => this.SynchronizationContext.Post(() => this.evaluateImageDimensionsButton.IsChecked = true);
		});
		this.fileActionsButton = this.Get<ToggleButton>(nameof(this.fileActionsButton));
		this.fileActionsMenu = ((ContextMenu)this.Resources[nameof(fileActionsMenu)].AsNonNull()).Also(it =>
		{
			it.Closed += (_, _) => this.SynchronizationContext.Post(() => this.fileActionsButton.IsChecked = false);
			it.Opened += (_, _) => this.SynchronizationContext.Post(() => this.fileActionsButton.IsChecked = true);
		});
		this.filterPanel = this.Get<Control>(nameof(filterPanel));
		SetupSidePanelExpander("formatParamsExpander", IsFormatParamsExpandedKey);
		this.framePlaybackOptionsButton = this.Get<ToggleButton>(nameof(framePlaybackOptionsButton));
		this.framePlaybackOptionsPopup = this.Get<Popup>(nameof(framePlaybackOptionsPopup)).Also(it =>
		{
			it.PlacementTarget = this.framePlaybackOptionsButton;
			it.Closed += (_, _) => this.SynchronizationContext.Post(() => this.framePlaybackOptionsButton.IsChecked = false);
			it.Opened += (_, _) => this.SynchronizationContext.Post(() =>
			{
				this.framePlaybackOptionsButton.IsChecked = true;
				this.SynchronizationContext.PostDelayed(() =>
					ToolTip.SetIsOpen(this.framePlaybackOptionsButton, false),
					100);
			});

			// [Workaround] Prevent handling pointer event by parent button
			it.AddHandler(PointerPressedEvent, (_, e) => e.Handled = true);
		});
		SetupFilterParamsSlider("greenColorAdjustment", ColorAdjustmentGroup);
		SetupFilterParamsSlider("highlightAdjustment", BrightnessAdjustmentGroup);
		this.histogramsButton = this.Get<ToggleButton>(nameof(histogramsButton));
		this.image = this.Get<Image>(nameof(image));
		this.imageContainerBorder = this.Get<Panel>(nameof(imageContainerBorder)).Also(it =>
		{
			it.GetObservable(BoundsProperty).Subscribe(new Observer<Rect>(_ =>
			{
				if (this.GetValue(IsPointerOverImageProperty) && this.latestPointerEventArgsOnImage != null)
					this.SetValue(PointerPositionOnImageControlProperty, this.latestPointerEventArgsOnImage.GetCurrentPoint(it).Position);
			}));
		});
		this.imageRendererComboBox = this.Get<ComboBox>(nameof(imageRendererComboBox));
		this.imageScrollViewer = this.Get<ScrollViewer>(nameof(this.imageScrollViewer)).Also(it =>
		{
			it.GetObservable(BoundsProperty).Subscribe(_ => this.ReportImageViewportSize(), skipOnNextDuringSubscription: true);
			it.GetObservable(ScrollViewer.ExtentProperty).Subscribe(this.OnImageScrollViewerExtentChanged, skipOnNextDuringSubscription: true);
			it.GetObservable(ScrollViewer.ExtentProperty).Subscribe(_ => this.RecordImageViewportCenter(), skipOnNextDuringSubscription: true);
			it.GetObservable(ScrollViewer.OffsetProperty).Subscribe(_ => this.RecordImageViewportCenter(), skipOnNextDuringSubscription: true);
			it.GetObservable(ScrollViewer.ViewportProperty).Subscribe(_ =>
			{
				this.updateIsImageViewerScrollableAction?.Schedule();
				this.ApplyPendingImageViewportCenter();
				this.RecordImageViewportCenter();
			}, skipOnNextDuringSubscription: true);
			it.AddHandler(PointerPressedEvent, (_, _) => this.pendingImageViewportCenter = null, RoutingStrategies.Tunnel, true);
		});
		this.syncViewButton = this.Get<ToggleButton>(nameof(syncViewButton));
		this.syncViewMenu = ((ContextMenu)this.Resources[nameof(syncViewMenu)].AsNonNull()).Also(it =>
		{
			it.Closed += (_, _) => this.SynchronizationContext.Post(() => this.syncViewButton.IsChecked = false);
			it.Opened += (_, _) => this.SynchronizationContext.Post(() => this.syncViewButton.IsChecked = true);
		});
		this.SetupSyncView();
		this.imageViewerGrid = this.Get<Control>(nameof(imageViewerGrid)).Also(it =>
		{
			it.GetObservable(BoundsProperty).Subscribe(new Observer<Rect>(_ =>
			{
				if (this.isFirstImageViewerBoundsChanged)
				{
					this.isFirstImageViewerBoundsChanged = false;
					this.hidePanelsByImageViewerSizeAction?.Reschedule();
				}
				else
					this.hidePanelsByImageViewerSizeAction?.Schedule(HidePanelsByImageViewerSizeDelay);
			}));
		});
		this.otherActionsButton = this.Get<ToggleButton>(nameof(otherActionsButton));
		this.otherActionsMenu = ((ContextMenu)this.Resources[nameof(otherActionsMenu)].AsNonNull()).Also(it =>
		{
#if DEBUG
			var toolsMenuItem = it.Items.OfType<MenuItem>().FirstOrDefault(item => item.Name == "toolsMenuItem");
			if (toolsMenuItem is not null)
			{
				toolsMenuItem.IsVisible = true;
				var editConfigMenuItem = toolsMenuItem.Items.OfType<MenuItem>().FirstOrDefault(item => item.Name == "editConfigMenuItem");
				if (editConfigMenuItem is not null)
					editConfigMenuItem.IsVisible = true;
			}
#endif
			it.Closed += (_, _) => this.SynchronizationContext.Post(() => this.otherActionsButton.IsChecked = false);
			it.Opened += (_, _) => this.SynchronizationContext.Post(() => this.otherActionsButton.IsChecked = true);
		});
		SetupSidePanelExpander("plane1ParamsExpander", IsPlane1ParamsExpandedKey);
		SetupSidePanelExpander("plane2ParamsExpander", IsPlane2ParamsExpandedKey);
		SetupSidePanelExpander("plane3ParamsExpander", IsPlane3ParamsExpandedKey);
		SetupFilterParamsSlider("redColorAdjustment", ColorAdjustmentGroup);
		SetupFilterParamsSlider("saturationAdjustment", ColorAdjustmentGroup);
		this.showUnfilteredImageButton = this.Get<ToggleButton>(nameof(showUnfilteredImageButton));
		SetupPressAndHoldButton(nameof(showUnfilteredImageButton), (session, isPressed) =>
		{
			// update state
			this.isShowingUnfilteredImageByButton = isPressed;
			this.UpdateShowingUnfilteredImage(session);

			// keep the button checked while the key is still being held, clicking the button has unchecked it
			if (session.ShowUnfilteredImage)
				this.showUnfilteredImageButton.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
		});
		var workingAreaColumnDefs = this.Get<Grid>("workingAreaGrid").ColumnDefinitions;
		this.histogramsPanelColumn = workingAreaColumnDefs[1].Also(column =>
		{
			column.GetObservable(ColumnDefinition.WidthProperty).Subscribe(new Observer<GridLength>(_ =>
			{
				if (this.DataContext is Session session && (session.IsHistogramsVisible || session.DirectoryFileList.IsPanelVisible))
					session.HistogramsPanelSize = column.Width.Value;
			}));
		});
		this.sidePanelColumn = workingAreaColumnDefs[5].Also(column =>
		{
			column.GetObservable(ColumnDefinition.WidthProperty).Subscribe(new Observer<GridLength>(_ =>
			{
				if (this.DataContext is Session session 
				    && (session.IsFilterPanelVisible || session.IsRenderingParametersPanelVisible))
				{
					session.RenderingParametersPanelSize = column.Width.Value;
				}
			}));
		});
		this.renderingParamsPanel = this.Get<Control>(nameof(renderingParamsPanel));
		this.renderingParamsPanelScrollViewer = this.Get<ScrollViewer>(nameof(renderingParamsPanelScrollViewer));
		SetupFilterParamsSlider("shadowAdjustment", BrightnessAdjustmentGroup);
#if DEBUG
		this.Get<Button>("testButton").IsVisible = true;
#endif
		SetupFilterParamsSlider("tintAdjustment", ColorAdjustmentGroup);
		SetupFilterParamsSlider("vibranceAdjustment", ColorAdjustmentGroup);
		SetupFilterParamsSlider("warmthAdjustment", ColorAdjustmentGroup);
		this.yuvToBgraConverterComboBox = this.Get<ComboBox>(nameof(yuvToBgraConverterComboBox));

		// load resources
		this.minImageViewerSizeToHidePanels = this.Application.FindResourceOrDefault<double>("Double/SessionControl.ImageViewer.MinSizeToHidePanels");
		this.imageScrollViewerPadding = this.Application.FindResourceOrDefault<Thickness>("Thickness/SessionControl.ImageViewer.Padding");

		// create scheduled actions
		this.hidePanelsByImageViewerSizeAction = new(() =>
		{
			if (this.imageViewerGrid.Bounds.Width > this.minImageViewerSizeToHidePanels)
			{
				this.keepHistogramsVisible = false;
				this.keepSidePanelVisible = false;
				return;
			}
			if (this.DataContext is not Session session)
				return;
			if ((session.IsFilterPanelVisible || session.IsRenderingParametersPanelVisible) && !this.keepSidePanelVisible)
			{
				session.IsFilterPanelVisible = false;
				session.IsRenderingParametersPanelVisible = false;
				return;
			}
			else
				this.keepSidePanelVisible = false;
			if (!this.keepHistogramsVisible)
			{
				session.IsHistogramsVisible = false;
				session.DirectoryFileList.IsPanelVisible = false;
			}
			else
				this.keepHistogramsVisible = false;
		});
		this.showProgressBarAction = new(() =>
			this.SetValue(CanShowProgressBarProperty, true));
		this.stopUsingSmallRenderedImageAction = new(() =>
		{
			if (this.useSmallRenderedImage)
			{
				this.Logger.LogTrace("Stop using small rendered image");
				this.useSmallRenderedImage = false;
				this.updateEffectiveRenderedImageAction?.Schedule();
				this.updateEffectiveRenderedImageIntModeAction?.Schedule();
			}
		});
		this.updateEffectiveRenderedImageAction = new(() =>
		{
			if (this.DataContext is not Session session)
				this.SetValue(EffectiveRenderedImageProperty, null);
			else if (this.useSmallRenderedImage && session.HasQuarterSizeRenderedImage)
				this.SetValue(EffectiveRenderedImageProperty, session.QuarterSizeRenderedImage);
			else
			{
				var image = session.RenderedImage;
				if (image != null)
				{
					// compare in pixels of screen, the bitmap is in 96 DPI so its size is in pixels
					var displaySize = session.ImageDisplaySize * session.ScreenPixelDensity;
					if (session.HasQuarterSizeRenderedImage 
						&& image.Size.Width >= displaySize.Width * 2 
						&& image.Size.Height >= displaySize.Height * 2)
					{
						this.SetValue(EffectiveRenderedImageProperty, session.QuarterSizeRenderedImage);
					}
					else
						this.SetValue(EffectiveRenderedImageProperty, session.RenderedImage);
				}
				else
				{
					// show thumbnail of the image reported latest as placeholder under the mask until the image is rendered
					this.SetValue(EffectiveRenderedImageProperty, session.RenderedImageThumbnail);
				}
			}
		});
		this.updateEffectiveRenderedImageIntModeAction = new(() =>
		{
			if (this.DataContext is not Session session)
				return;
			if (!session.HasRenderedImage)
			{
				// the thumbnail shown as placeholder is always scaled up, interpolating keeps it from being blocky
				this.SetValue(EffectiveRenderedImageInterpolationModeProperty, BitmapInterpolationMode.HighQuality);
			}
			else if (this.useSmallRenderedImage)
				this.SetValue(EffectiveRenderedImageInterpolationModeProperty, BitmapInterpolationMode.None);
			else
			{
				var image = this.GetValue(EffectiveRenderedImageProperty);
				if (image is not null)
				{
					// [Workaround] Make sure that instance is valid.
					try
					{
						_ = image.Size;
					}
					catch
					{
						image = null;
					}
				}
				if (image is not null)
				{
					// compare in pixels of screen, the bitmap is in 96 DPI so its size is in pixels
					var displaySize = session.ImageDisplaySize * session.ScreenPixelDensity;
					if (image.Size.Width - 1 > displaySize.Width || image.Size.Height - 1 > displaySize.Height)
						this.SetValue(EffectiveRenderedImageInterpolationModeProperty, BitmapInterpolationMode.HighQuality);
					else
						this.SetValue(EffectiveRenderedImageInterpolationModeProperty, BitmapInterpolationMode.None);
				}
			}
		});
		this.updateImageCursorAction = new(() =>
		{
			var screen = this.AttachedScreen;
			if (screen is null || !double.IsFinite(screen.Scaling) || screen.Scaling <= 0)
				return;
			var screenScaling = (int)(screen.Scaling * 100 + 0.5);
			ImageDraggingCursors.TryGetValue(screenScaling, out var draggingCursor);
			var cursorType = StandardCursorType.Arrow;
			if (this.GetValue(IsPointerOverImageProperty))
			{
				if (this.GetValue(IsPointerPressedOnImageProperty)
				    && this.IsImageViewerScrollable)
				{
					if (draggingCursor is null)
					{
						draggingCursor = LoadCursor("Image/Cursor.Hand", screen);
						ImageDraggingCursors[screenScaling] = draggingCursor;
					}
					this.image.Cursor = draggingCursor;
					return;
				}
			}
			if (this.imageCursorType != cursorType
			    || this.image.Cursor == draggingCursor)
            {
				this.imageCursorType = cursorType;
				this.image.Cursor = new Cursor(cursorType);
            }
		});
		this.updateImageViewerScrollBarsAction = new(() =>
		{
			var scrollBarVisibility = this.DataContext is Session session && (!session.FitImageToViewport || session.IsZooming)
				? ScrollBarVisibility.Auto
				: ScrollBarVisibility.Disabled;
			this.imageScrollViewer.HorizontalScrollBarVisibility = scrollBarVisibility;
			this.imageScrollViewer.VerticalScrollBarVisibility = scrollBarVisibility;
		});
		this.updateIsImageViewerScrollableAction = new(() =>
		{
			var contentSize = this.imageScrollViewer.Extent;
			var viewport = this.imageScrollViewer.Viewport;
			this.SetValue(IsImageViewerScrollableProperty, contentSize.Width > viewport.Width || contentSize.Height > viewport.Height);
		});
		this.updateSelectedImageDisplayPixelArgbStringAction = new(() =>
		{
			if (this.DataContext is not Session session)
			{
				this.SetValue(SelectedImageDisplayPixelArgbStringProperty, "");
				return;
			}
			var color = session.SelectedRenderedImagePixelColor;
			var hasAlpha = session.IsAlphaChannelAvailable;
			var prefix = hasAlpha ? "ARGB" : "RGB";
			var format = this.Settings.GetValueOrDefault(SettingKeys.SelectedRenderedImagePixelArgbColorFormat);
			var text = format switch
			{
				ArgbColorFormat.Fixed8Bit => Global.Run(() =>
				{
					var c8 = color.Color;
					return hasAlpha
						? $"{prefix}({c8.A:D3}, {c8.R:D3}, {c8.G:D3}, {c8.B:D3})"
						: $"{prefix}({c8.R:D3}, {c8.G:D3}, {c8.B:D3})";
				}),
				ArgbColorFormat.Normalized => hasAlpha
					? $"{prefix}({color.A / 65535.0:F4}, {color.R / 65535.0:F4}, {color.G / 65535.0:F4}, {color.B / 65535.0:F4})"
					: $"{prefix}({color.R / 65535.0:F4}, {color.G / 65535.0:F4}, {color.B / 65535.0:F4})",
				_ => Global.Run(() =>
				{
					var bits = Math.Clamp(session.SourceImageEffectiveBits, 1, 16);
					var shift = 16 - bits;
					var maxValue = (1 << bits) - 1;
					var width = maxValue.ToString().Length;
					var pad = $"D{width}";
					return hasAlpha
						? $"{prefix}({(color.A >> shift).ToString(pad)}, {(color.R >> shift).ToString(pad)}, {(color.G >> shift).ToString(pad)}, {(color.B >> shift).ToString(pad)})"
						: $"{prefix}({(color.R >> shift).ToString(pad)}, {(color.G >> shift).ToString(pad)}, {(color.B >> shift).ToString(pad)})";
				}),
			};
			this.SetValue(SelectedImageDisplayPixelArgbStringProperty, text);
		});
		this.updateSelectedImageDisplayPixelBoundsAction = new(() =>
		{
			if (this.DataContext is not Session session || (!this.GetValue(IsPointerOverImageProperty) && !this.IsSelectedPixelSynced) || session.IsZooming || !session.HasSelectedRenderedImagePixel)
			{
				this.SetValue(SelectedImageDisplayPixelBoundsProperty, default);
				return;
			}
			var x = (double)Math.Max(0, session.SelectedRenderedImagePixelPositionX);
			var y = (double)Math.Max(0, session.SelectedRenderedImagePixelPositionY);
			var scale = session.ImageDisplayScale;
			var screen = this.AttachedScreen;
			if (screen is not null)
				scale /= screen.Scaling; // [Workaround]
			if (!double.IsFinite(scale) || scale <= 0)
			{
				this.SetValue(SelectedImageDisplayPixelBoundsProperty, default);
				return;
			}
			x = (int)(x * scale + 0.5);
			y = (int)(y * scale + 0.5);
			if (scale <= 6.999)
			{
				x -= (7.0 - scale) * 0.5;
				y -= (7.0 - scale) * 0.5;
				this.SetValue(SelectedImageDisplayPixelBoundsProperty, new(x - 1, y - 1, 9, 9));
			}
			else
				this.SetValue(SelectedImageDisplayPixelBoundsProperty, new(x - 1, y - 1, scale + 2, scale + 2));
		});
		this.updateStatusBarStateAction = new(() =>
		{
			this.SetValue(StatusBarStateProperty, Global.Run(() =>
			{
				if (this.DataContext is not Session session)
					return StatusBarState.Inactive;
				if (session.HasRenderingError || session.InsufficientMemoryForRenderedImage)
					return StatusBarState.Error;
				if (session.IsSourceOpened)
					return StatusBarState.Active;
				return StatusBarState.Inactive;
			}));
		});
		
		// attach to self
		this.GetObservable(EffectiveRenderedImageInterpolationModeProperty).Subscribe(new Observer<BitmapInterpolationMode>(mode =>
		{
			RenderOptions.SetBitmapInterpolationMode(this.image, mode);
		}));
	}


	// Apply the centre of viewport kept by the session if the image is laid out larger than the viewport, and get whether it has been applied or not.
	bool ApplyPendingImageViewportCenter()
	{
		// check state
		if (this.pendingImageViewportCenter is not { } center)
			return false;
		var viewport = this.imageScrollViewer.Viewport;
		var extent = this.imageScrollViewer.Extent;
		if (extent.Width <= viewport.Width + 1 && extent.Height <= viewport.Height + 1)
			return false;

		// apply
		this.targetImageViewportCenter = null;
		this.ScrollImageScrollViewer(center, new Vector(0.5, 0.5));
		return true;
	}


	// Get the screen which displays the attached window.
	Screen? AttachedScreen => (this.attachedWindow as ASControls.IMainWindow)?.Screen;


	/// <summary>
	/// Whether the progress bar of image processing can be shown or not.
	/// </summary>
	/// <remarks>Showing is delayed after image processing started, so that short processing such as rendering each frame
	/// when playing frames doesn't make the progress bar flash. Hiding is performed immediately.</remarks>
	public bool CanShowProgressBar => this.GetValue(CanShowProgressBarProperty);


	/// <summary>
	/// Copy file name.
	/// </summary>
	public void CopyFileName()
	{
		if (this.DataContext is not Session session || !session.IsSourceOpened)
			return;
		session.SourceFileName?.Let(it =>
		{
			_ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(Path.GetFileName(it));
		});
	}


	/// <summary>
	/// Copy file path.
	/// </summary>
	public void CopyFilePath()
	{
		if (this.DataContext is not Session session || !session.IsSourceOpened)
			return;
		session.SourceFileName?.Let(it =>
		{
			_ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(it);
		});
	}


	// Create a new main window and wait for it to be opened, or return null if it cannot be created or it is closed before opening.
	async Task<ASControls.MainWindow?> CreateMainWindowAsync()
	{
		// create window, the view-model of the window is available only when the window-created action is called, which happens after the window has been created
		var windowCreatedTaskSource = new TaskCompletionSource<ASControls.MainWindow>();
		if (!await this.Application.ShowMainWindowAsync(windowCreatedTaskSource.SetResult))
		{
			this.Logger.LogError("Unable to create new main window");
			return null;
		}
		var window = await windowCreatedTaskSource.Task;

		// wait for opening
		if (!window.IsOpened)
		{
			var openedTaskSource = new TaskCompletionSource<bool>();
			void OnWindowClosed(object? sender, EventArgs e) => openedTaskSource.TrySetResult(false);
			void OnWindowOpened(object? sender, EventArgs e) => openedTaskSource.TrySetResult(true);
			window.Closed += OnWindowClosed;
			window.Opened += OnWindowOpened;
			try
			{
				if (!await openedTaskSource.Task)
				{
					this.Logger.LogWarning("New main window was closed before opening");
					return null;
				}
			}
			finally
			{
				window.Closed -= OnWindowClosed;
				window.Opened -= OnWindowOpened;
			}
		}
		return window;
	}


	// Decrease value of given slider.
	void DecreaseSliderValue(Slider slider)
	{
		// change value
		var value = Math.Max(slider.Minimum, slider.Value - slider.TickFrequency);
		slider.Value = Math.Abs(value) <= 0.001 ? 0 : value;

		// keep focus on slider so that arrow keys keep changing value
		slider.Focus();
	}


	/// <summary>
	/// Command to decrease value of given slider.
	/// </summary>
	public ICommand DecreaseSliderValueCommand { get; }


	/// <summary>
	/// Drop data to this control.
	/// </summary>
	/// <param name="data">Dropped data.</param>
	/// <param name="keyModifiers">Key modifiers.</param>
	/// <returns>True if data has been accepted.</returns>
	public async Task<bool> DropDataAsync(IDataTransfer data, KeyModifiers keyModifiers)
	{
		// get file names
		var fileNames = Global.RunOrDefault(() => data.TryGetFiles()?.Let(it =>
		{
			var fileNames = new List<string>();
			foreach (var file in it)
			{
				var fileName = file.TryGetLocalPath();
				if (!string.IsNullOrEmpty(fileName))
					fileNames.Add(fileName);
			}
			return fileNames;
		}));
		if (fileNames.IsNullOrEmpty())
			return false;

		// get window
		if (this.attachedWindow == null)
			return false;

		// open files (prompt for open mode when multiple files are dropped)
		await this.OpenFilesAsync(fileNames, preferNewSession: true);
		return true;
	}


	/// <summary>
	/// Get effective rendered image to display.
	/// </summary>
	public IImage? EffectiveRenderedImage => this.GetValue(EffectiveRenderedImageProperty);


	// Interpolation mode for rendered image.
	BitmapInterpolationMode EffectiveRenderedImageInterpolationMode => this.GetValue(EffectiveRenderedImageInterpolationModeProperty);


	/// <summary>
	/// Hide scroll bars of image viewer automatically.
	/// </summary>
	public bool HideImageViewerScrollBarsAutomatically => this.GetValue(HideImageViewerScrollBarsAutomaticallyProperty);


	// Increase value of given slider.
	void IncreaseSliderValue(Slider slider)
	{
		// change value
		var value = Math.Min(slider.Maximum, slider.Value + slider.TickFrequency);
		slider.Value = Math.Abs(value) <= 0.001 ? 0 : value;

		// keep focus on slider so that arrow keys keep changing value
		slider.Focus();
	}


	/// <summary>
	/// Command to increase value of given slider.
	/// </summary>
	public ICommand IncreaseSliderValueCommand { get; }


	// Check whether the focus is in the bottom panel or not.
	bool IsFocusedOnBottomPanel => this.attachedWindow?.FocusManager.GetFocusedElement() is Visual focusedVisual
		&& (focusedVisual == this.bottomPanelContainer || this.bottomPanelContainer.IsVisualAncestorOf(focusedVisual));


	/// <summary>
	/// Check whether image viewer is scrollable in current state or not.
	/// </summary>
	public bool IsImageViewerScrollable => this.GetValue(IsImageViewerScrollableProperty);


	/// <summary>
	/// Check whether the pointer is over the image or not.
	/// </summary>
	public bool IsPointerOverImage => this.GetValue(IsPointerOverImageProperty);


	/// <summary>
	/// Check whether the pointer is pressing on the image or not.
	/// </summary>
	public bool IsPointerPressedOnImage => this.GetValue(IsPointerPressedOnImageProperty);
	
	
	// Load cursor from resource.
	static Cursor LoadCursor(string resourceKey, Screen screen)
	{
		var image = IAppSuiteApplication.Current.FindResourceOrDefault<IImage?>(resourceKey) ?? throw new ArgumentException();
		var imageSize = image.Size;
		var maxSide = IAppSuiteApplication.Current.FindResourceOrDefault("Double/Cursor.MaxSide", 30.0);
		var scaleX = maxSide / imageSize.Width;
		var scaleY = maxSide / imageSize.Height;
		var scale = Math.Min(scaleX, scaleY);
		var scaling = screen.Scaling;
		if (!double.IsFinite(scaling) || scaling <= 0)
			scaling = 1;
		var cursorWidth = (int)(imageSize.Width * scale * scaling + 0.5);
		var cursorHeight = (int)(imageSize.Height * scale * scaling + 0.5);
		var cursorBitmap = new RenderTargetBitmap(new(cursorWidth, cursorHeight));
		using var cursorDrawingContext = cursorBitmap.CreateDrawingContext();
		image.Draw(cursorDrawingContext, new(default, imageSize), new(0, 0, cursorWidth, cursorHeight));
		return new(cursorBitmap, new(cursorWidth >> 1, cursorHeight >> 1));
	}


	/// <summary>
	/// Move to specific frame.
	/// </summary>
	public async Task MoveToSpecificFrame()
	{
		// check state
		if (this.DataContext is not Session session)
			return;
		if (!session.HasMultipleFrames)
			return;

		// find window
		if (this.attachedWindow == null)
			return;

		// select frame number
		var selectFrameNumber = await new FrameNumberSelectionDialog()
		{
			FrameCount = session.FrameCount,
			InitialFrameNumber = session.FrameNumber,
		}.ShowDialog<int?>(this.attachedWindow);
		if (selectFrameNumber == null)
			return;

		// move to frame
		if (this.DataContext == session)
			session.FrameNumber = selectFrameNumber.Value;
	}


	/// <summary>
	/// Called when clicking on menu item of align to integer.
	/// </summary>
	public void OnAlignToIntegerMenuItemClick(object? sender, RoutedEventArgs e)
	{
		if (this.DataContext is not Session session)
			return;
		if (sender is not MenuItem menuItem || !int.TryParse(menuItem.Tag as string, out var bytes))
			return;
		if (this.alignToIntegerMenu.PlacementTarget is not { } control)
			return;
		(control.Name switch
		{
			"alignImageHeightButton" => session.AlignImageHeightCommand,
			"alignImageWidthButton" => session.AlignImageWidthCommand,
			"alignRowStride1Button" => session.AlignRowStride1Command,
			"alignRowStride2Button" => session.AlignRowStride2Command,
			"alignRowStride3Button" => session.AlignRowStride3Command,
			_ => null,
		})?.TryExecute(bytes);
	}


	// Application string resources updated.
	void OnApplicationStringsUpdated(object? sender, EventArgs e)
	{
		// refresh names shown by combo boxes, the names are resolved from string resources without change notification
		RefreshComboBoxContent(this.colorSpaceComboBox);
		RefreshComboBoxContent(this.imageRendererComboBox);
		RefreshComboBoxContent(this.yuvToBgraConverterComboBox);
	}
	
	
	// Called when attached screen changed.
	void OnAttachedScreenChanged()
	{
		this.Logger.LogWarning("Attached screen changed");
		this.ReportScreenPixelDensity();
		this.updateImageCursorAction.Schedule();
		this.updateSelectedImageDisplayPixelBoundsAction.Schedule();
	}


	// Called when attached to logical tree.
	protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
	{
		// call base
		base.OnAttachedToLogicalTree(e);

		// enable drag-drop
		this.AddHandler(DragDrop.DragOverEvent, this.OnDragOver);
		this.AddHandler(DragDrop.DropEvent, this.OnDrop);

		// add event handlers
		this.Application.StringsUpdated += this.OnApplicationStringsUpdated;
		ColorSpace.CustomNameChanged += this.OnColorSpaceCustomNameChanged;
		this.AddHandler(PointerWheelChangedEvent, this.OnPointerWheelChanged, RoutingStrategies.Tunnel);

		// attach to settings
		var settings = this.Settings;
		settings.SettingChanged += this.OnSettingChanged;
		this.SetValue(HideImageViewerScrollBarsAutomaticallyProperty, settings.GetValueOrDefault(SettingKeys.HideImageViewerScrollBarsAutomatically));
		this.SetValue(ShowProcessInfoProperty, settings.GetValueOrDefault(SettingKeys.ShowProcessInfo));
		this.SetValue(ShowSelectedRenderedImagePixelArgbColorProperty, settings.GetValueOrDefault(SettingKeys.ShowSelectedRenderedImagePixelArgbColor));
		this.SetValue(ShowSelectedRenderedImagePixelLabColorProperty, settings.GetValueOrDefault(SettingKeys.ShowSelectedRenderedImagePixelLabColor));
		this.SetValue(ShowSelectedRenderedImagePixelXyzColorProperty, settings.GetValueOrDefault(SettingKeys.ShowSelectedRenderedImagePixelXyzColor));

		// attach to window
		this.attachedWindow = this.FindLogicalAncestorOfType<Avalonia.Controls.Window>()?.Also(it =>
			it.PropertyChanged += this.OnWindowPropertyChanged);
		this.OnAttachedScreenChanged();

		// attach to coordinator of Sync View
		this.AttachToSyncViewManager();
	}
	
	
	// Called to attach to session.
	void OnAttachToSession(Session session)
	{
		// attach
		session.ImageSavingCompleted += this.OnImageSavingCompleted;
		session.PropertyChanged += this.OnSessionPropertyChanged;
		this.canOpenSourceFile.Bind(session.OpenSourceFileCommand, new Session.SourceFileParam { FileName = "" });
		this.canSaveAsNewProfile.Bind(session.SaveAsNewProfileCommand, "");
		this.canSaveFilteredImage.Bind(session.SaveFilteredImageCommand, new Session.ImageSavingParams());
		this.canSaveProfile.Bind(session.SaveProfileCommand);
		this.canSaveRenderedImage.Bind(session.SaveRenderedImageCommand, new Session.ImageSavingParams());
		this.canShowEvaluateImageDimensionsMenu.Update(session.IsSourceOpened);
		this.UpdateCanShowProgressBar();

		// setup panels
		this.AttachToDirectoryFileList(session.DirectoryFileList);
		this.AttachToSessionForSyncView(session);
		this.UpdateBottomPanelState();
		this.UpdateSidePanelState(session);
		this.UpdateLeftPanelState(session);

		// update rendered image
		this.updateEffectiveRenderedImageAction.Schedule();
		this.updateEffectiveRenderedImageIntModeAction.Schedule();

		// show the part of image which was shown by the view of the session before, such as in another window or before duplicating or restoring the session, once the image has been laid out
		this.pendingImageViewportCenter = session.ImageViewportCenter;
		
		// update state, the scroll bars are updated before laying out the image viewer so that the content is not limited to the viewport
		this.ReportImageViewportSize();
		this.ReportScreenPixelDensity();
		this.updateImageViewerScrollBarsAction.Execute();
		this.updateSelectedImageDisplayPixelArgbStringAction.Schedule();
		this.updateSelectedImageDisplayPixelBoundsAction.Schedule();
		this.updateStatusBarStateAction.Schedule();
	}


	// Called when attached to visual tree.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
		// call base
        base.OnAttachedToVisualTree(e);

		// update state
		this.isFirstImageViewerBoundsChanged = true;

		// [Workaround] Force refreshing status bar state to make background applied as expected
		this.SetValue(StatusBarStateProperty, StatusBarState.None);
		this.updateStatusBarStateAction.Reschedule();
    }


	// Called when custom name of color space changed.
    void OnColorSpaceCustomNameChanged(object? sender, ColorSpaceEventArgs e) =>
        RefreshComboBoxContent(this.colorSpaceComboBox);


    // Called when detached from logical tree.
    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
	{
		// disable drag-drop
		this.RemoveHandler(DragDrop.DragOverEvent, this.OnDragOver);
		this.RemoveHandler(DragDrop.DropEvent, this.OnDrop);

		// remove event handlers
		this.Application.StringsUpdated -= this.OnApplicationStringsUpdated;
		ColorSpace.CustomNameChanged -= this.OnColorSpaceCustomNameChanged;
		this.RemoveHandler(PointerWheelChangedEvent, this.OnPointerWheelChanged);

		// detach from settings
		this.Settings.SettingChanged -= this.OnSettingChanged;

		// detach from window
		this.attachedWindow = this.attachedWindow?.Let(it =>
		{
			it.PropertyChanged -= this.OnWindowPropertyChanged;
			return (Avalonia.Controls.Window?)null;
		});
		this.OnAttachedScreenChanged();

		// detach from coordinator of Sync View
		this.DetachFromSyncViewManager();

		// call base
		base.OnDetachedFromLogicalTree(e);
	}
    
    
    // Called to detach from session.
    void OnDetachFromSession(Session session)
    {
	    // stop showing the image without filters
	    if (this.isShowingUnfilteredImageByButton || this.isShowingUnfilteredImageByKey)
	    {
		    this.isShowingUnfilteredImageByButton = false;
		    this.isShowingUnfilteredImageByKey = false;
		    this.UpdateShowingUnfilteredImage(session);
	    }

	    // detach
	    session.ImageSavingCompleted -= this.OnImageSavingCompleted;
	    session.PropertyChanged -= this.OnSessionPropertyChanged;
	    this.DetachFromDirectoryFileList(session.DirectoryFileList);
	    this.DetachFromSessionForSyncView(session);
	    this.pendingImageViewportCenter = null;
	    this.canOpenSourceFile.Unbind();
	    this.canSaveAsNewProfile.Unbind();
	    this.canSaveFilteredImage.Unbind();
	    this.canSaveProfile.Unbind();
	    this.canSaveRenderedImage.Unbind();
	    this.canShowEvaluateImageDimensionsMenu.Update(false);
	    this.showProgressBarAction.Cancel(); // no pending showing of progress bar is carried to the next session
	    this.SetValue(CanShowProgressBarProperty, false);
	    this.updateEffectiveRenderedImageAction.Execute();
	    
	    // dismiss notification
	    if (this.insufficientMemoryForRenderedImagesNotification is not null)
	    {
		    this.insufficientMemoryForRenderedImagesNotification.Dismiss();
		    this.insufficientMemoryForRenderedImagesNotification = null;
	    }
	    
	    // update state
	    this.keepHistogramsVisible = false;
	    this.keepSidePanelVisible = false;
	    this.ReportImageViewportSize();
	    this.ReportScreenPixelDensity();
	    this.updateSelectedImageDisplayPixelBoundsAction.Schedule();
	    this.updateStatusBarStateAction.Schedule();
    }
    
    
    // Called when double clicked on brightness adjustment UI.
    void OnDoubleClickedOnBrightnessAdjustmentUI(Control control)
    {
	    if (this.DataContext is not Session session)
		    return;
	    string controlName = control.Name ?? "";
	    if (controlName.StartsWith("brightness"))
		    session.BrightnessAdjustment = 0;
	    else if (controlName.StartsWith("highlight"))
		    session.HighlightAdjustment = 0;
	    else if (controlName.StartsWith("shadow"))
		    session.ShadowAdjustment = 0;
    }
    
    
    // Called when double clicked on color adjustment UI.
    void OnDoubleClickedOnColorAdjustmentUI(Control control)
    {
	    if (this.DataContext is not Session session)
		    return;
	    string controlName = control.Name ?? "";
	    if (controlName.StartsWith("red"))
		    session.RedColorAdjustment = 0;
	    else if (controlName.StartsWith("green"))
		    session.GreenColorAdjustment = 0;
	    else if (controlName.StartsWith("blue"))
		    session.BlueColorAdjustment = 0;
	    else if (controlName.StartsWith("saturation"))
		    session.SaturationAdjustment = 0;
	    else if (controlName.StartsWith("tint"))
		    session.TintAdjustment = 0;
	    else if (controlName.StartsWith("vibrance"))
		    session.VibranceAdjustment = 0;
	    else if (controlName.StartsWith("warmth"))
		    session.WarmthAdjustment = 0;
    }
    
    
    // Called when double clicked on contrast adjustment UI.
    void OnDoubleClickedOnContrastAdjustmentUI(Control control)
    {
	    if (this.DataContext is not Session session)
		    return;
	    session.ContrastAdjustment = 0;
    }


	// Called when drag over.
	void OnDragOver(object? sender, DragEventArgs e)
	{
		if (e.DataTransfer.HasFiles && !this.IsDraggingDirectoryFilesOverList(e))
		{
			e.DragEffects = DragDropEffects.Copy;
			e.Handled = true;
		}
		else
			e.DragEffects = DragDropEffects.None;
	}


	// Called when dropped.
	void OnDrop(object? sender, DragEventArgs e)
	{
		if (this.IsDraggingDirectoryFilesOverList(e))
			return;
		_ = this.DropDataAsync(e.DataTransfer, e.KeyModifiers);
		e.Handled = true;
	}


	// Called when complete dragging splitter of histograms panel.
	void OnHistogramsPanelSplitterDragCompleted(object? sender, VectorEventArgs e) =>
		this.stopUsingSmallRenderedImageAction.Schedule();


	// Called when start dragging splitter of histograms panel.
	void OnHistogramsPanelSplitterDragStarted(object? sender, VectorEventArgs e) =>
		this.StartUsingSmallRenderedImage();


	// Called when double tap on image.
	void OnImageDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (this.DataContext is not Session session)
			return;
		if (session.FitImageToViewport)
		{
			session.FitImageToViewport = false;
			if (session.ZoomToCommand.CanExecute(1.0))
				session.ZoomToCommand.TryExecute(1.0);
		}
		else
			session.FitImageToViewport = true;
	}


	// Called when pinching on image viewer.
	void OnImagePinch(object? sender, PinchEventArgs e)
	{
		// check state
		if (this.DataContext is not Session session || session.RenderedImage is null)
			return;

		// capture initial state on the first event of the gesture
		if (this.pinchInitialScale is null)
		{
			var initialScale = session.ImageDisplayScale;
			if (!double.IsFinite(initialScale))
				return;
			var contentSize = this.imageScrollViewer.Extent;
			if (contentSize.Width <= 0 || contentSize.Height <= 0)
				return;
			this.pinchInitialScale = initialScale;
		}

		// refresh focal point each frame so the anchor follows the user's fingers
		this.gesturePivotInViewport = new Vector(e.ScaleOrigin.X, e.ScaleOrigin.Y);

		// use small image while gesture streams; the debounced restore fires once events stop
		this.StartUsingSmallRenderedImage();
		this.stopUsingSmallRenderedImageAction.Reschedule(StopUsingSmallRenderedImageDelayFast);

		// drive zoom (pivot fields tell OnSessionPropertyChanged how to anchor)
		this.isZoomingByGesture = true;
		try
		{
			if (session.FitImageToViewport)
				session.FitImageToViewport = false;
			else
				this.SetupTargetImageViewportPivot();
			var newScale = this.pinchInitialScale.Value * e.Scale;
			session.ZoomTo(newScale, animate: false);
		}
		finally
		{
			this.isZoomingByGesture = false;
		}

		// mark handled
		e.Handled = true;
	}


	// Called when pinch ended on image viewer.
	void OnImagePinchEnded(object? sender, PinchEndedEventArgs e)
	{
		// remember the pinched scale so subsequent zoom commands operate from here
		if (this.pinchInitialScale is not null && this.DataContext is Session session)
		{
			var finalScale = session.ImageDisplayScale;
			if (double.IsFinite(finalScale))
				session.RequestedImageDisplayScale = finalScale;
		}

		// clear gesture state
		this.pinchInitialScale = null;
		this.gesturePivotInViewport = null;
		this.targetImageViewportPivot = null;
		this.targetImageViewportPivotAnchor = null;

		// mark handled
		e.Handled = true;
	}


	// Called when pointer leave from image.
	void OnImagePointerLeave(object? sender, PointerEventArgs e)
	{
		// ignore the leaving reported while an element inside the image holds the pointer capture, the pointer is still on the image in that case
		if (e.Pointer.Captured is Visual captured && captured.FindAncestorOfType<Image>(true) == this.image)
			return;

		// clear the state because the pointer left the image
		this.latestPointerEventArgsOnImage = null;
		this.SetValue(IsPointerOverImageProperty, false);
		this.SetValue(PointerPositionOnImageControlProperty, new Point(-1, -1));
		(this.DataContext as Session)?.SelectRenderedImagePixel(-1, -1);
		this.updateSelectedImageDisplayPixelBoundsAction.Execute();
		this.UpdateSyncedPixel();
	}


	// Called when pointer moved on image.
	void OnImagePointerMoved(object? sender, PointerEventArgs e)
	{
		// report position
		var point = e.GetCurrentPoint(this.imageContainerBorder);
		this.latestPointerEventArgsOnImage = e;
		this.SetValue(PointerPositionOnImageControlProperty, point.Position);
		this.SetValue(IsPointerOverImageProperty, true);

		// move image
		this.imagePointerPressedContentPosition?.Let(it =>
		{
			point = e.GetCurrentPoint(this.imageScrollViewer);
			if (point.Properties.IsLeftButtonPressed)
			{
				var bounds = this.imageScrollViewer.Bounds;
				if (bounds.Width > 0 && bounds.Height > 0)
					this.ScrollImageScrollViewer(it, new Vector(point.Position.X / bounds.Width, point.Position.Y / bounds.Height));
			}
			else
			{
				this.imagePointerPressedContentPosition = null;
				this.stopUsingSmallRenderedImageAction.Schedule();
			}
		});

		// select pixel on image
		this.SelectImageDisplayPixel(e);
	}


	// Called when pressing on image viewer.
	void OnImagePointerPressed(object? sender, PointerPressedEventArgs e)
	{
		if (e.Pointer.Type == PointerType.Mouse)
		{
			this.SetValue(IsPointerPressedOnImageProperty, true);
			if (this.IsImageViewerScrollable)
			{
				var pointer = e.GetCurrentPoint(this.imageScrollViewer);
				if (pointer.Properties.IsLeftButtonPressed)
				{
					var contentSize = this.imageScrollViewer.Extent;
					var offset = this.imageScrollViewer.Offset;
					if (contentSize.Width > 0 && contentSize.Height > 0)
					{
						this.imagePointerPressedContentPosition = new Vector(
							(pointer.Position.X + offset.X) / contentSize.Width, 
							(pointer.Position.Y + offset.Y) / contentSize.Height);
						this.StartUsingSmallRenderedImage();
					}
				}
			}
		}
	}


	// Called when releasing pointer from image viewer.
	void OnImagePointerReleased(object? sender, PointerReleasedEventArgs e)
	{
		this.imagePointerPressedContentPosition = null;
		this.stopUsingSmallRenderedImageAction.Schedule();
		this.SetValue(IsPointerPressedOnImageProperty, false);
	}


	// Called when magnify gesture on touchpad detected.
	void OnImagePointerTouchPadGestureMagnify(object? sender, PointerDeltaEventArgs e)
	{
		// only the leader can be zoomed in Sync View, the gesture is received without activating the window
		if (this.IsFollowingSyncedState(out _, out _))
		{
			e.Handled = true;
			return;
		}

		// check state
		if (this.DataContext is not Session session || session.RenderedImage is null)
			return;

		// extract scale delta following ULogViewer LogChart pattern
		var delta = e.Delta;
		var magnitude = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
		if (magnitude < 0.001)
			return;
		var sign = Math.Sign(delta.X);
		if (sign == 0)
			sign = Math.Sign(delta.Y);
		if (sign == 0)
			return;

		// validate scrollviewer state
		var initialScale = session.ImageDisplayScale;
		var contentSize = this.imageScrollViewer.Extent;
		if (!double.IsFinite(initialScale) || contentSize.Width <= 0 || contentSize.Height <= 0)
			return;

		// expose the gesture pivot (current cursor position) so OnSessionPropertyChanged anchors the zoom here
		var pivot = e.GetPosition(this.imageScrollViewer);
		this.gesturePivotInViewport = new Vector(pivot.X, pivot.Y);

		// use small image while gesture streams; the debounced restore fires once events stop
		this.StartUsingSmallRenderedImage();
		this.stopUsingSmallRenderedImageAction.Reschedule(StopUsingSmallRenderedImageDelayFast);

		// drive zoom around the captured pivot
		this.isZoomingByGesture = true;
		try
		{
			if (session.FitImageToViewport)
				session.FitImageToViewport = false;
			else
				this.SetupTargetImageViewportPivot();

			var newScale = initialScale * (1.0 + sign * magnitude);
			var appliedScale = session.ZoomTo(newScale, animate: false);
			if (double.IsFinite(appliedScale))
				session.RequestedImageDisplayScale = appliedScale;
		}
		finally
		{
			this.isZoomingByGesture = false;
		}

		// re-select pixel under cursor since the image scale changed
		this.SelectImageDisplayPixel(e);

		// mark handled
		e.Handled = true;
	}


	// Called when image saving completed.
	void OnImageSavingCompleted(object? sender, Session.ImageSavingCompletedEventArgs e)
	{
		if (this.attachedWindow is null)
			return;
		// ReSharper disable once SuspiciousTypeConversion.Global
		if (this.attachedWindow is ASControls.INotificationPresenter notificationPresenter)
		{
			notificationPresenter.AddNotification(new ASControls.Notification().Also(notification =>
			{
				if (e.IsSucceeded)
				{
					if (Platform.IsOpeningFileManagerSupported)
					{
						notification.Actions = new List<ASControls.NotificationAction>
						{
							new ASControls.NotificationAction().Also(action =>
							{
								action.Command = new Command(() =>
								{
									Platform.OpenFileManager(e.FileName);
									notification.Dismiss();
								});
								action.BindToResource(ASControls.NotificationAction.NameProperty, this, "String/SessionControl.ShowFileInExplorer");
							})
						};
					}
					notification.BindToResource(ASControls.Notification.IconProperty, this, "Image/Icon.Success.Colored.Gradient");
					notification.Bind(ASControls.Notification.MessageProperty, new FormattedString().Also(it =>
					{
						it.BindToResource(FormattedString.FormatProperty, this, "String/SessionControl.ImageSavingSucceeded");
						it.Arg1 = e.FileName;
					}));
				}
				else
				{
					notification.BindToResource(ASControls.Notification.IconProperty, this, "Image/Icon.Error.Colored.Gradient");
					notification.Bind(ASControls.Notification.MessageProperty, new FormattedString().Also(it =>
					{
						it.BindToResource(FormattedString.FormatProperty, this, "String/SessionControl.ImageSavingFailed");
						it.Arg1 = e.FileName;
					}));
				}
			}));
		}
		else
		{
			new ASControls.MessageDialog().Also(it =>
			{
				if (e.IsSucceeded)
				{
					it.Icon = ASControls.MessageDialogIcon.Success;
					it.Message = new FormattedString().Also(it =>
					{
						it.BindToResource(FormattedString.FormatProperty, this, "String/SessionControl.ImageSavingSucceeded");
						it.Arg1 = e.FileName;
					});
				}
				else
				{
					it.Icon = ASControls.MessageDialogIcon.Error;
					it.Message = new FormattedString().Also(it =>
					{
						it.BindToResource(FormattedString.FormatProperty, this, "String/SessionControl.ImageSavingFailed");
						it.Arg1 = e.FileName;
					});
				}
			}).ShowDialog(this.attachedWindow);
		}
	}
	
	
	// Called when extent of image scroll viewer changed.
	void OnImageScrollViewerExtentChanged(Size extent)
	{
		// log and update scrollability
		this.Logger.LogTrace("Image viewer extent changed to {x:F1}x{y:F1}", extent.Width, extent.Height);
		this.updateIsImageViewerScrollableAction.Schedule();

		// apply pivot anchor (precise single-shot, also keeps animated zoom on-pivot per frame)
		if (this.targetImageViewportPivot.HasValue && this.targetImageViewportPivotAnchor.HasValue)
		{
			var pivot = this.targetImageViewportPivot.Value;
			var anchor = this.targetImageViewportPivotAnchor.Value;
			this.targetImageViewportCenter = null;
			this.ScrollImageScrollViewer(pivot, anchor);
			// keep pivot fields set across animated zoom frames; clear after a one-shot apply
			if (this.DataContext is not Session s || !s.IsZooming)
			{
				this.targetImageViewportPivot = null;
				this.targetImageViewportPivotAnchor = null;
			}
			return;
		}

		// apply the centre kept by the session again on every layout until user moves the view, the image may be laid out at other sizes before it is opened and rendered
		if (this.ApplyPendingImageViewportCenter())
			return;

		// apply view-center fallback (e.g. fit-mode rearrange or non-pivot layout change)
		if (this.targetImageViewportCenter.HasValue)
		{
			var center = this.targetImageViewportCenter.Value;
			this.targetImageViewportCenter = null;
			this.ScrollImageScrollViewer(center, new Vector(0.5, 0.5));
		}
	}


	// Called when pressing on image scroll viewer.
	void OnImageScrollViewerPointerPressed(object? sender, PointerPressedEventArgs e)
	{
		this.imageScrollViewer.Focusable = true;
		this.imageScrollViewer.Focus();
		this.imageScrollViewer.Focusable = false;
	}


	// Called to handle key down event.
    internal void OnPreviewKeyDown(KeyEventArgs e)
    {
		// call base
		if (e.Handled)
			return;

		// check focus, keys are left to the content of the bottom panel
		var isFocusedOnBottomPanel = this.IsFocusedOnBottomPanel;
		var isFocusedOnEditor = isFocusedOnBottomPanel || (this.attachedWindow?.FocusManager.GetFocusedElement()?.Let(it => 
			it is TextBox || it is NumericUpDown) ?? false);

		// get session
		if (this.DataContext is not Session session)
			return;

		// handle key event
		this.pressedKeys.Add(e.Key);
		var isCtrlPressed = Platform.IsMacOS 
			? (e.KeyModifiers & KeyModifiers.Meta) != 0 
			: (e.KeyModifiers & KeyModifiers.Control) != 0;
		if (isCtrlPressed)
		{
			switch (e.Key)
			{
				case Key.D0:
					if (!isFocusedOnEditor)
					{
						session.FitImageToViewport = true;
						e.Handled = true;
					}
					break;
				case Key.D1:
					if (!isFocusedOnEditor)
					{
						if (session.FitImageToViewport)
						{
							session.RequestedImageDisplayScale = 1.0;
							session.FitImageToViewport = false;
						}
						else
							session.ZoomToCommand.TryExecute(1.0);
						e.Handled = true;
					}
					break;
				case Key.O:
				{
					if (isFocusedOnBottomPanel && Platform.IsNotMacOS)
						break;
					_ = this.OpenSourceFile();
					e.Handled = true;
					break;
				}
				case Key.OemPlus:
					if (!isFocusedOnEditor)
					{
						if (session.FitImageToViewport)
						{
							session.RequestedImageDisplayScale = session.ImageDisplayScale;
							session.FitImageToViewport = false;
						}
						session.ZoomInCommand.Execute(null);
						e.Handled = true;
					}
					break;
				case Key.OemMinus:
					if (!isFocusedOnEditor)
					{
						if (session.FitImageToViewport)
						{
							session.RequestedImageDisplayScale = session.ImageDisplayScale;
							session.FitImageToViewport = false;
						}
						session.ZoomOutCommand.Execute(null);
						e.Handled = true;
					}
					break;
				case Key.S:
					if (isFocusedOnBottomPanel && Platform.IsNotMacOS)
						break;
					_ = this.SaveImage();
					e.Handled = true;
					break;
			}
		}
		else if (e.KeyModifiers == KeyModifiers.None)
		{
			switch (e.Key)
			{
				case Key.D:
					// show the image without filters while the key is being held, which repeats this event
					if (!isFocusedOnEditor && !this.IsFocusedOnDirectoryFileList && session.IsFilteringRenderedImageNeeded)
					{
						this.isShowingUnfilteredImageByKey = true;
						this.UpdateShowingUnfilteredImage(session);
						e.Handled = true;
					}
					break;
				case Key.F:
					// show the image of another window in Sync View while the key is being held, which repeats this event
					if (!isFocusedOnEditor && !this.IsFocusedOnDirectoryFileList && this.IsSyncViewEnabled)
					{
						this.isBlinkComparingByKey = true;
						this.UpdateBlinkComparison();
						e.Handled = true;
					}
					break;
			}
		}
	}


    // Called to handle key up event.
	internal void OnPreviewKeyUp(KeyEventArgs e)
	{
		// release the key showing the image without filters, no matter where the focus is or whether the event has been handled or not
		if (e.Key == Key.D && this.isShowingUnfilteredImageByKey)
		{
			this.StopShowingUnfilteredImageByKey(this.DataContext as Session);
			this.pressedKeys.Remove(e.Key);
			e.Handled = true;
			return;
		}

		// release the key showing the image of another window
		if (e.Key == Key.F && this.isBlinkComparingByKey)
		{
			this.isBlinkComparingByKey = false;
			this.UpdateBlinkComparison();
			this.pressedKeys.Remove(e.Key);
			e.Handled = true;
			return;
		}

		// call base
		if (e.Handled)
		{
			this.pressedKeys.Remove(e.Key);
			return;
		}

		// check focus
		var focusedElement = this.attachedWindow?.FocusManager.GetFocusedElement();
		if (focusedElement is Visual focusedVisual)
		{
			if (focusedElement is TextBox || focusedElement is NumericUpDown || this.IsFocusedOnBottomPanel || this.IsFocusedOnDirectoryFileList)
			{
				this.pressedKeys.Remove(e.Key);
				return;
			}
			if (focusedVisual.FindAncestorOfType<SessionControl>(true) != this)
			{
				this.pressedKeys.Remove(e.Key);
				return;
			}
		}

		// prevent handling key without pressing
		if (!this.pressedKeys.Contains(e.Key))
			return;

		// get session
		if (this.DataContext is not Session session)
			return;

		// handle key event
		if (e.KeyModifiers == 0)
		{
			switch (e.Key)
			{
				case Key.End:
					session.MoveToLastFrameCommand.TryExecute();
					break;
				case Key.Home:
					session.MoveToFirstFrameCommand.TryExecute();
					break;
				case Key.PageDown:
					session.MoveToNextFrameCommand.TryExecute();
					break;
				case Key.PageUp:
					session.MoveToPreviousFrameCommand.TryExecute();
					break;
				default:
					return;
			}
			e.Handled = true;
		}
		this.pressedKeys.Remove(e.Key);
	}


	// Called when changing mouse wheel.
	void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
	{
		// check state
		if (!this.imageScrollViewer.IsPointerOver)
			return;

		// only the leader can be scrolled and zoomed in Sync View, the wheel is received without activating the window
		if (this.IsFollowingSyncedState(out _, out _))
		{
			e.Handled = true;
			return;
		}

		// drop the pivot and zoom if needed, scrolling is left to the scroll viewer
		this.pendingImageViewportCenter = null;
		if (this.targetImageViewportPivot.HasValue)
		{
			this.Logger.LogDebug("Drop viewport pivot");
			this.targetImageViewportPivot = null;
			this.targetImageViewportPivotAnchor = null;
		}
		if (this.latestPointerEventArgsOnImage is not null)
			this.SelectImageDisplayPixel(this.latestPointerEventArgsOnImage);
		if ((e.KeyModifiers & KeyModifiers.Control) == 0)
			return;
		if (this.DataContext is not Session session || !session.IsSourceOpened || session.FitImageToViewport)
			return;
		var zoomed = false;
		if (e.Delta.Y > 0)
		{
			for (var i = (int)(e.Delta.Y + 0.5); i > 0; --i)
			{
				if (session.ZoomInCommand.TryExecute())
					zoomed = true;
			}
		}
		else if (e.Delta.Y < 0)
		{
			for (var i = (int)(e.Delta.Y - 0.5); i < 0; ++i)
			{
				if (session.ZoomOutCommand.TryExecute())
					zoomed = true;
			}
		}
		e.Handled = zoomed;
	}


	// Called when property changed.
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
	{
		base.OnPropertyChanged(change);
		var property = change.Property;
		if (property == DataContextProperty)
		{
			if (change.OldValue is Session oldSession)
				this.OnDetachFromSession(oldSession);
			if (change.NewValue is Session newSession)
				this.OnAttachToSession(newSession);
		}
		else if (property == EffectiveRenderedImageProperty)
			this.updateEffectiveRenderedImageIntModeAction.Schedule();
		else if (property == IsImageViewerScrollableProperty
			|| property == IsPointerOverImageProperty
			|| property == IsPointerPressedOnImageProperty)
        {
			this.updateImageCursorAction.Schedule();
        }
    }


	// Called when property of session changed.
	void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (sender is not Session session)
			return;
		switch (e.PropertyName)
		{
			case nameof(Session.FitImageToViewport):
				{
					// [Workaround] rearrange scroll viewer of the image viewer
					var padding = this.imageScrollViewer.Padding;
					this.imageScrollViewer.Padding = new Thickness(-1);
					this.imageScrollViewer.Padding = padding;
					this.pendingImageViewportCenter = null;
					this.targetImageViewportCenter = new Vector(0.5, 0.5);
					
					// update scroll viewer
					this.updateImageViewerScrollBarsAction.Schedule();
					break;
				}
			case nameof(Session.IsActivated):
				// the key is released in another tab
				if (!session.IsActivated)
					this.StopShowingUnfilteredImageByKey(session);
				break;
			case nameof(Session.HasRenderingError):
			case nameof(Session.InsufficientMemoryForRenderedImage):
				if (session.InsufficientMemoryForRenderedImage)
				{
					if (this.insufficientMemoryForRenderedImagesNotification is null && this.attachedWindow is not null)
					{
						if (this.attachedWindow is ASControls.INotificationPresenter notificationPresenter)
						{
							this.insufficientMemoryForRenderedImagesNotification = new ASControls.Notification().Also(notification =>
							{
								notification.Actions = new List<ASControls.NotificationAction>
								{
									new ASControls.NotificationAction().Also(action =>
									{
										action.Command = new Command(() =>
										{
											_ = this.Application.ShowApplicationOptionsDialogAsync(ApplicationOptionsDialog.MaxRenderedImagesMemoryUsageSection);
											notification.Dismiss();
										});
										action.BindToResource(ASControls.NotificationAction.NameProperty, this, "String/SessionControl.ApplicationOptions");
									})
								};
								notification.BindToResource(ASControls.Notification.IconProperty, this, "Image/Icon.Warning.Colored");
								notification.BindToResource(ASControls.Notification.MessageProperty, this, "String/SessionControl.InsufficientMemoryForRenderedImage");
								notification.Timeout = null;
							});
							notificationPresenter.AddNotification(this.insufficientMemoryForRenderedImagesNotification);
						}
						else
						{
							_ = new ASControls.MessageDialog().Also(it =>
							{
								it.Icon = ASControls.MessageDialogIcon.Warning;
								it.Message = this.Application.GetObservableString("SessionControl.InsufficientMemoryForRenderedImage");
							}).ShowDialog(this.attachedWindow);
						}
					}
				}
				else if (this.insufficientMemoryForRenderedImagesNotification is not null)
				{
					this.insufficientMemoryForRenderedImagesNotification.Dismiss();
					this.insufficientMemoryForRenderedImagesNotification = null;
				}
				this.updateStatusBarStateAction.Schedule();
				break;
			case nameof(Session.ImageDisplaySize):
			{
				// log the new size
				var imageSize = session.ImageDisplaySize;
				this.Logger.LogTrace("Image display size: {w:F1}x{h:F1}", imageSize.Width, imageSize.Height);

				// refresh pivot per frame for active zoom (cursor stable for animated zoom; updated per event for gesture)
				if (this.targetImageViewportPivot.HasValue)
					this.SetupTargetImageViewportPivot();
				// no pivot path active — preserve current view center for non-zoom layout changes
				else if (!session.FitImageToViewport)
				{
					var viewportSize = this.imageScrollViewer.Viewport;
					var viewportOffset = this.imageScrollViewer.Offset;
					var contentSize = this.imageScrollViewer.Extent;
					if (contentSize.Width > 0 && contentSize.Height > 0)
					{
						this.targetImageViewportCenter = new Vector(
							(viewportOffset.X + viewportSize.Width / 2) / contentSize.Width,
							(viewportOffset.Y + viewportSize.Height / 2) / contentSize.Height);
					}
				}

				// schedule dependent updates, the image to be shown also depends on the size because the size changes without zooming when fitting to viewport or moving to another screen
				this.updateSelectedImageDisplayPixelBoundsAction.Schedule();
				this.updateEffectiveRenderedImageAction.Schedule();
				this.updateEffectiveRenderedImageIntModeAction.Schedule();
				break;
			}
			case nameof(Session.IsFilterPanelVisible):
				if (session.IsFilterPanelVisible)
				{
					this.keepSidePanelVisible = true;
					session.IsRenderingParametersPanelVisible = false;
				}
				this.UpdateSidePanelState(session);
				break;
			case nameof(Session.IsHistogramsVisible):
				if (session.IsHistogramsVisible)
				{
					this.keepHistogramsVisible = true;
					session.DirectoryFileList.IsPanelVisible = false;
				}
				this.UpdateLeftPanelState(session);
				break;
			case nameof(Session.IsProcessingImage):
				this.UpdateCanShowProgressBar();
				break;
			case nameof(Session.IsRenderingImage):
				if (session.IsRenderingImage && this.insufficientMemoryForRenderedImagesNotification is not null)
				{
					this.insufficientMemoryForRenderedImagesNotification.Dismiss();
					this.insufficientMemoryForRenderedImagesNotification = null;
				}
				break;
			case nameof(Session.IsRenderingParametersPanelVisible):
				if (session.IsRenderingParametersPanelVisible)
				{
					this.keepSidePanelVisible = true;
					session.IsFilterPanelVisible = false;
				}
				this.UpdateSidePanelState(session);
				break;
			case nameof(Session.IsSourceOpened):
				this.canShowEvaluateImageDimensionsMenu.Update(session.IsSourceOpened);
				this.updateStatusBarStateAction.Schedule();
				break;
			case nameof(Session.IsZooming):
				if (session.IsZooming)
				{
					this.Logger.LogTrace("Start zooming, fit image to viewport: {fitToViewport}", session.FitImageToViewport);
					this.pendingImageViewportCenter = null;
					this.StartUsingSmallRenderedImage();
				}
				else
				{
					this.Logger.LogTrace("Stop zooming");
					if (!this.stopUsingSmallRenderedImageAction.IsScheduled)
						this.stopUsingSmallRenderedImageAction.Execute();
					if (this.latestPointerEventArgsOnImage is not null)
						this.SelectImageDisplayPixel(this.latestPointerEventArgsOnImage);
				}
				this.SetupTargetImageViewportPivot();
				this.updateImageViewerScrollBarsAction.Schedule();
				this.updateSelectedImageDisplayPixelBoundsAction.Schedule();
				break;
			case nameof(Session.QuarterSizeRenderedImage):
			case nameof(Session.RenderedImage):
				this.updateEffectiveRenderedImageAction.Execute();
				if (this.latestPointerEventArgsOnImage is not null) // select pixel of new image which is pointed by pointer
					this.SelectImageDisplayPixel(this.latestPointerEventArgsOnImage);
				break;
			case nameof(Session.RenderedImageThumbnail):
				this.updateEffectiveRenderedImageAction.Execute();
				break;
			case nameof(Session.RenderingParametersPanelSize):
				// follow the width set without dragging the splitter, such as when restoring state
				this.UpdateSidePanelState(session);
				break;
			case nameof(Session.IsAlphaChannelAvailable):
			case nameof(Session.SelectedRenderedImagePixelColor):
			case nameof(Session.SourceImageEffectiveBits):
				this.updateSelectedImageDisplayPixelArgbStringAction.Schedule();
				break;
			case nameof(Session.SelectedRenderedImagePixelPositionX):
			case nameof(Session.SelectedRenderedImagePixelPositionY):
				this.updateSelectedImageDisplayPixelBoundsAction.Schedule();
				break;
		}
	}


	// Called when setting changed.
	void OnSettingChanged(object? sender, SettingChangedEventArgs e)
	{
		if (e.Key == SettingKeys.HideImageViewerScrollBarsAutomatically)
			this.SetValue(HideImageViewerScrollBarsAutomaticallyProperty, (bool)e.Value);
		else if (e.Key == SettingKeys.HideStatusBarInSyncView)
			this.UpdateLayoutForSyncView();
		else if (e.Key == SettingKeys.SelectedRenderedImagePixelArgbColorFormat)
			this.updateSelectedImageDisplayPixelArgbStringAction.Schedule();
		else if (e.Key == SettingKeys.ShowProcessInfo)
			this.SetValue(ShowProcessInfoProperty, (bool)e.Value);
		else if (e.Key == SettingKeys.ShowSelectedRenderedImagePixelArgbColor)
			this.SetValue(ShowSelectedRenderedImagePixelArgbColorProperty, (bool)e.Value);
		else if (e.Key == SettingKeys.ShowSelectedRenderedImagePixelLabColor)
			this.SetValue(ShowSelectedRenderedImagePixelLabColorProperty, (bool)e.Value);
		else if (e.Key == SettingKeys.ShowSelectedRenderedImagePixelXyzColor)
			this.SetValue(ShowSelectedRenderedImagePixelXyzColorProperty, (bool)e.Value);
		else if (e.Key == SettingKeys.UseSmallToolbarsInSyncView)
			this.UpdateLayoutForSyncView();
	}


	// Called when a button of side panel toolbar is clicked.
	void OnSidePanelButtonClick(object? sender, RoutedEventArgs e)
	{
		// check state
		if (sender is not ToggleButton { IsChecked: true })
			return;

		// move focus to the first control of the side panel which has been opened, after its controls have been templated by layout
		this.SynchronizationContext.Post(() =>
		{
			var panel = this.DataContext switch
			{
				Session { IsFilterPanelVisible: true } => this.filterPanel,
				Session { IsRenderingParametersPanelVisible: true } => this.renderingParamsPanel,
				_ => null,
			};
			if (panel is null)
				return;
			panel.UpdateLayout();
			panel.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(it => it.Focusable
				&& KeyboardNavigation.GetIsTabStop(it)
				&& it.IsEffectivelyEnabled
				&& it.IsEffectivelyVisible)?.Focus();
		});
	}


	// Called when complete dragging splitter of side panel.
	void OnSidePanelSplitterDragCompleted(object? sender, VectorEventArgs e) =>
		this.stopUsingSmallRenderedImageAction.Schedule();


	// Called when start dragging splitter of side panel.
	void OnSidePanelSplitterDragStarted(object? sender, VectorEventArgs e) =>
		this.StartUsingSmallRenderedImage();


	/// <summary>
	/// Called when test button clicked.
	/// </summary>
	public async Task OnTestButtonClick()
	{
		if (this.attachedWindow == null)
			return;
		var fileName = (await this.attachedWindow.StorageProvider.OpenFilePickerAsync(new())).Let(it => 
			it.Count == 1 ? it[0].TryGetLocalPath() : null);
		if (string.IsNullOrEmpty(fileName))
			return;
		
		using var dataSource = await FFmpegVideoDataSource.TryCreateAsync(this.Application, fileName);
	}


	// Called when property of window changed.
	void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
	{
		var property = e.Property;
		if (property == WindowBase.IsActiveProperty)
		{
			// releasing the key is not reported to an inactive window
			if (this.attachedWindow?.IsActive != true)
				this.StopShowingUnfilteredImageByKey(this.DataContext as Session);
		}
		else if (property == ASControls.MainWindow.ScreenProperty)
			this.OnAttachedScreenChanged();
		else if (property == HeightProperty || property == WidthProperty)
		{
			this.StartUsingSmallRenderedImage();
			this.stopUsingSmallRenderedImageAction.Reschedule(StopUsingSmallRenderedImageDelay);
		}
		else if (property == Avalonia.Controls.Window.WindowStateProperty)
		{
			if ((WindowState)e.OldValue.AsNonNull() == WindowState.Maximized 
				|| (WindowState)e.NewValue.AsNonNull() == WindowState.Maximized)
			{
				this.StartUsingSmallRenderedImage();
				this.stopUsingSmallRenderedImageAction.Reschedule(StopUsingSmallRenderedImageDelay);
			}
		}
	}


	/// <summary>
	/// Open frame playback options UI.
	/// </summary>
	public void OpenFramePlaybackOptionsPopup() =>
		this.framePlaybackOptionsPopup.Open();


	// Open source file.
	async Task OpenSourceFile()
	{
		// find window
		if (this.attachedWindow == null)
		{
			Logger.LogError("No window to show open file dialog");
			return;
		}

		// select files
		var storageProvider = this.attachedWindow.StorageProvider;
		var files = await storageProvider.OpenFilePickerAsync(new()
		{
			AllowMultiple = true,
			SuggestedStartLocation = await this.TryGetStartLocationAsync(storageProvider, this.PersistentState.GetValueOrDefault(LastOpenedSourceFileDirectoryKey)),
		});
		var fileNames = new List<string>(files.Count);
		foreach (var file in files)
		{
			var fileName = file.TryGetLocalPath();
			if (!string.IsNullOrEmpty(fileName))
				fileNames.Add(fileName);
		}
		if (fileNames.Count == 0)
			return;

		// keep directory for next selection
		Path.GetDirectoryName(fileNames[0])?.Let(it => this.PersistentState.SetValue(LastOpenedSourceFileDirectoryKey, it));

		// open files
		await this.OpenFilesAsync(fileNames, preferNewSession: false);
	}


	// Open given file in the active session of given workspace if it is empty, or in a new session right after it, and make the session active.
	static void OpenFileInWorkspace(Workspace workspace, Session.SourceFileParam param, ImageRenderingProfile profile)
	{
		// select session
		var session = workspace.ActivatedSession ?? workspace.Sessions.FirstOrDefault();
		if (session is null || session.IsSourceOpened || session.IsOpeningSource)
		{
			var index = session is not null ? workspace.Sessions.IndexOf(session) : -1;
			session = workspace.CreateAndAttachSession(index >= 0 ? index + 1 : workspace.Sessions.Count);
		}

		// open file
		session.OpenSourceFileCommand.TryExecute(param);
		session.Profile = profile;
		workspace.ActivatedSession = session;
	}


	// Open the given files. When multiple files are selected the user is asked whether to view them
	// independently (one session per file) or play them as a single frame sequence. The files replace the
	// source of the current session unless a new session is preferred, such as opening files by dragging and dropping.
	internal async Task OpenFilesAsync(IList<string> fileNames, bool preferNewSession)
	{
		// check state
		if (fileNames.Count == 0 || this.attachedWindow == null)
			return;
		if (this.DataContext is not Session session)
		{
			Logger.LogError("No session to open files");
			return;
		}

		// single file
		if (fileNames.Count == 1)
		{
			// select session to open file in
			var singleFileWorkspace = preferNewSession
				&& this.Settings.GetValueOrDefault(SettingKeys.CreateNewSessionForDragDropFile)
				&& session.IsSourceOpened
				? session.Owner as Workspace
				: null;

			// skip opening the file which is already opened in current session
			if (singleFileWorkspace is null && PathEqualityComparer.Default.Equals(session.SourceFileName, fileNames[0]))
				return;

			// open file
			if (singleFileWorkspace is not null)
				singleFileWorkspace.CreateAndAttachSession(new Session.SourceFileParam { FileName = fileNames[0] });
			else
				this.OpenSourceFile(fileNames[0]);
			return;
		}

		// ask how to open multiple files
		var modeDialog = new MultiFileOpeningDialog { FileCount = fileNames.Count };
		var mode = await modeDialog.ShowDialog<MultiFileOpeningMode?>(this.attachedWindow);
		if (mode is null)
			return; // cancelled, or dialog closed without selecting a mode

		// play as a single frame sequence
		if (mode == MultiFileOpeningMode.FrameSequence)
		{
			if (preferNewSession
				&& this.Settings.GetValueOrDefault(SettingKeys.CreateNewSessionForDragDropFile)
				&& session.IsSourceOpened
				&& session.Owner is Workspace sequenceWorkspace)
			{
				var index = sequenceWorkspace.Sessions.IndexOf(session);
				var newSession = sequenceWorkspace.CreateAndAttachSession(index >= 0 ? index + 1 : sequenceWorkspace.Sessions.Count);
				newSession.OpenSourceFilesCommand.TryExecute(new Session.SourceFilesParam { FileNames = fileNames });
			}
			else
				session.OpenSourceFilesCommand.TryExecute(new Session.SourceFilesParam { FileNames = fileNames });
			return;
		}

		// view independently in separate windows: one window per file
		if (mode is MultiFileOpeningMode.InSeparateWindows or MultiFileOpeningMode.SyncView)
		{
			// check number of files, which has been checked by the dialog
			if (fileNames.Count > MultiFileOpeningDialog.MaxFileCountInSeparateWindows)
				return;

			// select profile
			var windowsProfile = await this.SelectProfileToOpenFilesAsync();
			if (windowsProfile is null)
				return;

			// open files
			await this.OpenFilesInWindowsAsync(fileNames, windowsProfile);

			// turn Sync View on and lay out the windows
			if (mode == MultiFileOpeningMode.SyncView)
				await this.LayoutMainWindowsWithSyncViewAsync(modeDialog.SyncViewLayout);
			return;
		}

		// view independently in current window: one session per file
		if (fileNames.Count > 8)
		{
			await new ASControls.MessageDialog()
			{
				Icon = ASControls.MessageDialogIcon.Warning,
				Message = this.GetResourceObservable("String/SessionControl.MaxDragDropFileCountReached"),
			}.ShowDialog(this.attachedWindow);
			return;
		}
		var profile = await this.SelectProfileToOpenFilesAsync();
		if (profile is null)
			return;
		if (session.Owner is not Workspace workspace)
			return;
		var independentIndex = workspace.Sessions.IndexOf(session);
		if (independentIndex >= 0)
			++independentIndex;
		else
			independentIndex = workspace.Sessions.Count;
		// state of session is updated asynchronously after opening the file, so the current session is tracked by the local state instead
		var isCurrentSessionUsed = session.IsSourceOpened;
		foreach (var fileName in fileNames)
		{
			if (isCurrentSessionUsed)
				workspace.CreateAndAttachSession(independentIndex++, new Session.SourceFileParam { FileName = fileName }, profile);
			else
			{
				session.OpenSourceFileCommand.TryExecute(new Session.SourceFileParam { FileName = fileName });
				session.Profile = profile;
				isCurrentSessionUsed = true;
			}
		}
	}


	// Open each of the given files in a main window, the first one in the window of this control, the others in the other main windows in the same desktop from the most recently active one, then in new windows if there are not enough of them.
	async Task OpenFilesInWindowsAsync(IList<string> fileNames, ImageRenderingProfile profile)
	{
		// check state
		if (this.attachedWindow is not ASControls.MainWindow currentWindow)
			return;

		// select existing windows in the same desktop, which are the ones laid out together
		var windows = new List<ASControls.MainWindow> { currentWindow };
		foreach (var window in this.Application.RecentlyActiveMainWindows.ToArray())
		{
			if (windows.Count >= fileNames.Count)
				break;
			if (window != currentWindow && !window.IsClosed && ASControls.WindowExtensions.IsInSameDesktop(window, currentWindow))
				windows.Add(window);
		}

		// create windows for the rest of files
		while (windows.Count < fileNames.Count)
		{
			var window = await this.CreateMainWindowAsync();
			if (window is null)
				break;
			windows.Add(window);
		}

		// open files
		for (var i = 0; i < windows.Count; ++i)
		{
			if (windows[i].DataContext is not Workspace workspace)
			{
				this.Logger.LogError("No workspace to open '{fileName}'", fileNames[i]);
				continue;
			}
			OpenFileInWorkspace(workspace, new Session.SourceFileParam { FileName = fileNames[i] }, profile);
		}
	}
	void OpenSourceFile(string fileName)
	{
		// check state
		if (this.DataContext is not Session session)
		{
			Logger.LogError("No session to open source file");
			return;
		}
		var command = session.OpenSourceFileCommand;
		var param = new Session.SourceFileParam { FileName = fileName };
		if (!command.CanExecute(param))
		{
			Logger.LogError("Cannot change source file in current state");
			return;
		}

		// open file
		command.Execute(param);
	}


	/// <summary>
	/// <see cref="ICommand"/> to open source file.
	/// </summary>
	public ICommand OpenSourceFileCommand { get; }


	/// <summary>
	/// Get the latest pointer position on the image control.
	/// </summary>
	public Point PointerPositionOnImageControl => this.GetValue(PointerPositionOnImageControlProperty);


	// Record the centre of viewport of image to Session, so that the view showing the session next can show the same part of image. Session drops the centre while the image is fitted to viewport.
	void RecordImageViewportCenter()
	{
		// check state
		if (this.attachedWindow is null || this.pendingImageViewportCenter.HasValue || this.DataContext is not Session session)
			return;
		var viewportSize = this.imageScrollViewer.Viewport;
		var contentSize = this.imageScrollViewer.Extent;
		if (viewportSize.Width <= 0 || viewportSize.Height <= 0 || contentSize.Width <= 0 || contentSize.Height <= 0)
			return;

		// record
		var offset = this.imageScrollViewer.Offset;
		session.ImageViewportCenter = new Vector(
			(offset.X + viewportSize.Width / 2) / contentSize.Width,
			(offset.Y + viewportSize.Height / 2) / contentSize.Height);
	}


	// [Workaround] Force refreshing content shown by given combo box, including the content of its selection box.
	static void RefreshComboBoxContent(ComboBox comboBox)
	{
		var template = comboBox.ItemTemplate;
		comboBox.ItemTemplate = null;
		comboBox.ItemTemplate = template;
	}


	// Report viewport of image to Session.
	void ReportImageViewportSize()
	{
		if (this.DataContext is not Session session)
			return;
		var bounds = this.imageScrollViewer.Bounds;
		var padding = this.imageScrollViewerPadding;
		var width = Math.Max(0, bounds.Width - padding.Left - padding.Right);
		var height = Math.Max(0, bounds.Height - padding.Top - padding.Bottom);
		session.ImageViewportSize = new Size(width, height);
	}


	// Report screen pixel density to Session.
	void ReportScreenPixelDensity()
	{
		if (this.DataContext is not Session session)
			return;
		if (this.AttachedScreen is not { } screen)
			return;
		var scaling = screen.Scaling;
		if (!double.IsFinite(scaling) || scaling <= 0)
			return;
		session.ScreenPixelDensity = scaling;
	}


	// Save as new profile.
	async Task SaveAsNewProfile()
	{
		// check state
		if (this.DataContext is not Session session)
		{
			Logger.LogError("No session to save as new profile");
			return;
		}

		// find window
		if (this.attachedWindow == null)
		{
			Logger.LogError("No window to show dialog");
			return;
		}

		// get name
		var name = session.GenerateNameForNewProfile();
		while (true)
		{
			// input name
			name = await new ASControls.TextInputDialog()
			{
				InitialText = name,
				Message = this.GetResourceObservable("String/SessionControl.InputNameOfProfile"),
			}.ShowDialog(this.attachedWindow);
			if (string.IsNullOrWhiteSpace(name))
				return;

			// check name
			if (ImageRenderingProfiles.ValidateNewUserDefinedProfileName(name))
				break;

			// show message for duplicate name
			await new ASControls.MessageDialog()
			{
				Icon = ASControls.MessageDialogIcon.Warning,
				Message = string.Format(this.Application.GetStringNonNull("SessionControl.DuplicateNameOfProfile"), name),
			}.ShowDialog(this.attachedWindow);
		}

		// save as new profile
		session.SaveAsNewProfileCommand.Execute(name);
	}


	/// <summary>
	/// <see cref="ICommand"/> to save parameters as new profile.
	/// </summary>
	public ICommand SaveAsNewProfileCommand { get; }


	// Save image to file.
	async Task SaveImage()
	{
		// check state
		if (this.DataContext is not Session session)
		{
			Logger.LogError("No session to save rendered image");
			return;
		}

		// find window
		if (this.attachedWindow is null)
		{
			Logger.LogError("No window to show dialog");
			return;
		}

		// stop playing frames to keep the image being saved same as the image user sees
		session.StopPlayingFrames();

		// select image to save
		var saveFilteredImage = false;
		if (session.IsFilteringRenderedImageNeeded)
		{
			var result = await new ASControls.MessageDialog()
			{
				Buttons = ASControls.MessageDialogButtons.YesNoCancel,
				DefaultResult = ASControls.MessageDialogResult.Yes,
				Icon = ASControls.MessageDialogIcon.Question,
				Message = this.GetResourceObservable("String/SessionControl.ConfirmSavingFilteredImage")
			}.ShowDialog(this.attachedWindow);
			if (result == ASControls.MessageDialogResult.Cancel)
				return;
			saveFilteredImage = (result == ASControls.MessageDialogResult.Yes);
		}

		// select file
		var app = (App)this.Application;
		var storageProvider = this.attachedWindow.StorageProvider;
		var fileName = (await storageProvider.SaveFilePickerAsync(new()
		{
			FileTypeChoices =
			[
				new(app.GetStringNonNull("FileType.Jpeg"))
				{
					Patterns = [ "*.jpg", "*.jpeg", "*.jpe", "*.jfif" ],
				},
				new(app.GetStringNonNull("FileType.Png"))
				{
					Patterns = [ "*.png" ],
				},
				new(app.GetStringNonNull("FileType.RawBgra"))
				{
					Patterns = [ "*.bgra" ],
				},
				new(app.GetStringNonNull("FileType.Tiff"))
				{
					Patterns = [ "*.tif", "*.tiff" ],
				}
			],
			SuggestedFileName = session.SourceFileName?.Let(it => Path.GetFileNameWithoutExtension(it) + ".jpg") ?? $"Export_{session.ImageWidth}x{session.ImageHeight}.jpg",
			SuggestedStartLocation = await this.TryGetStartLocationAsync(storageProvider, this.PersistentState.GetValueOrDefault(LastSavedImageDirectoryKey)),
		}))?.Let(it => it.TryGetLocalPath());
		if (string.IsNullOrEmpty(fileName))
			return;

		// keep directory for next selection
		Path.GetDirectoryName(fileName)?.Let(it => this.PersistentState.SetValue(LastSavedImageDirectoryKey, it));

		// check format
		FileFormat? fileFormat = null;
		if (FileFormats.TryGetFormatsByFileName(fileName, out var fileFormats))
			fileFormat = fileFormats.First();

		// find encoder
		var parameters = new Session.ImageSavingParams { FileName = fileName };
		if (fileFormat != null && Media.ImageEncoders.ImageEncoders.TryGetEncoderByFormat(fileFormat, out var encoder))
			parameters.Encoder = encoder;

		// select options, the image is saved as PNG if there is no encoder for the format
		var outputFormat = parameters.Encoder?.Format ?? FileFormats.Png;
		if (outputFormat == FileFormats.Jpeg || outputFormat == FileFormats.Png || outputFormat == FileFormats.Tiff)
		{
			// show dialog
			var isColorSpaceManagementEnabled = session.IsColorSpaceManagementEnabled;
			var options = await new ImageEncodingOptionsDialog
			{
				FileFormat = outputFormat,
				ImageColorSpace = session.GetColorSpaceOfImageToSave(saveFilteredImage),
			}.ShowDialog<Media.ImageEncoders.ImageEncodingOptions?>(this.attachedWindow);
			if (options is null)
				return;
			parameters.Options = options.Value;

			// wait for the image which is rendered again after changing color space management by the application options shown from the dialog
			if (session.IsColorSpaceManagementEnabled != isColorSpaceManagementEnabled)
				await session.WaitForImageReadyAsync(CancellationToken.None);
		}

		// save
		if (saveFilteredImage)
			session.SaveFilteredImageCommand.TryExecute(parameters);
		else
			session.SaveRenderedImageCommand.TryExecute(parameters);
	}


	/// <summary>
	/// <see cref="ICommand"/> to save image to file.
	/// </summary>
	public ICommand SaveImageCommand { get; }


	// Save parameters to current profile, or save them as new profile if current profile cannot be saved.
	async Task SaveOrSaveAsNewProfile()
	{
		// check state
		if (this.DataContext is not Session session)
		{
			Logger.LogError("No session to save profile");
			return;
		}

		// save to current profile
		if (session.SaveProfileCommand.TryExecute())
			return;

		// save as new profile
		await this.SaveAsNewProfile();
	}


	/// <summary>
	/// <see cref="ICommand"/> to save parameters to current profile, or save them as new profile if current profile cannot be saved.
	/// </summary>
	public ICommand SaveOrSaveAsNewProfileCommand { get; }


	// Scroll given point of image scroll viewer to specific position of viewport.
	void ScrollImageScrollViewer(Vector contentPosition, Vector viewportPosition)
	{
		var viewportSize = this.imageScrollViewer.Viewport;
		var contentSize = this.imageScrollViewer.Extent;
		var offsetX = (contentSize.Width * contentPosition.X) - (viewportSize.Width * viewportPosition.X);
		var offsetY = (contentSize.Height * contentPosition.Y) - (viewportSize.Height * viewportPosition.Y);
		if (offsetX < 0)
			offsetX = 0;
		else if (offsetX + viewportSize.Width > contentSize.Width)
			offsetX = contentSize.Width - viewportSize.Width;
		if (offsetY < 0)
			offsetY = 0;
		else if (offsetY + viewportSize.Height > contentSize.Height)
			offsetY = contentSize.Height - viewportSize.Height;
		this.imageScrollViewer.Offset = new Vector(offsetX, offsetY);
	}
	
	
	/// <summary>
	/// Get formatted ARGB string of the selected pixel on the rendered image. Format depends on <see cref="SettingKeys.SelectedRenderedImagePixelArgbColorFormat"/>.
	/// </summary>
	public string SelectedImageDisplayPixelArgbString => this.GetValue(SelectedImageDisplayPixelArgbStringProperty);


	/// <summary>
	/// Bounds of selected pixel for displaying.
	/// </summary>
	public Rect SelectedImageDisplayPixelBounds => this.GetValue(SelectedImageDisplayPixelBoundsProperty);


	// Select pixel on rendered image.
	void SelectImageDisplayPixel(PointerEventArgs e)
	{
		if (this.DataContext is not Session session)
			return;
		var image = session.RenderedImage;
		if (image is not null)
		{
			var position = e.GetPosition(this.image);
			var imageBounds = this.image.Bounds;
			if (position.X >= 0 && position.X < imageBounds.Width && position.Y >= 0 && position.Y < imageBounds.Height)
			{
				var relativeX = (position.X / imageBounds.Width);
				var relativeY = (position.Y / imageBounds.Height);
				session.SelectRenderedImagePixel((int)(image.Size.Width * relativeX), (int)(image.Size.Height * relativeY));
			}
			else
				session.SelectRenderedImagePixel(-1, -1);
		}
		else
			session.SelectRenderedImagePixel(-1, -1);
		this.updateSelectedImageDisplayPixelBoundsAction.Execute();
		this.UpdateSyncedPixel();
	}


	// Ask user to select the profile to open multiple files with, or return null if user cancels.
	Task<ImageRenderingProfile?> SelectProfileToOpenFilesAsync()
	{
		if (this.attachedWindow is null)
			return Task.FromResult<ImageRenderingProfile?>(null);
		return new ImageRenderingProfileSelectionDialog().Also(it =>
		{
			it.Bind(ImageRenderingProfileSelectionDialog.MessageProperty, this.GetResourceObservable("String/SessionControl.SelectProfileToOpenFiles"));
		}).ShowDialog<ImageRenderingProfile?>(this.attachedWindow);
	}


	// Set frame rate of playing frames to the given value.
	void SetFramePlaybackRate(int frameRate)
	{
		if (this.DataContext is not Session session)
			return;
		session.IsFramePlaybackRateUnlimited = false; // selecting a frame rate explicitly means playing with limited frame rate
		session.FramePlaybackRate = frameRate;
	}


	/// <summary>
	/// <see cref="ICommand"/> to set frame rate of playing frames. The parameter is <see cref="int"/>.
	/// </summary>
	public ICommand SetFramePlaybackRateCommand { get; }


	// Setup proper pivot for zooming image.
	void SetupTargetImageViewportPivot()
	{
		// check state
		if (this.DataContext is not Session session)
			return;

		// compute pivot from gesture or cursor while a zoom is in progress
		if (session.IsZooming || this.isZoomingByGesture)
		{
			var viewportSize = this.imageScrollViewer.Viewport;
			var viewportOffset = this.imageScrollViewer.Offset;
			var contentSize = this.imageScrollViewer.Extent;
			if (viewportSize.Width <= 0 || viewportSize.Height <= 0 || contentSize.Width <= 0 || contentSize.Height <= 0)
				return;
			Vector pivotInViewport;
			if (this.isZoomingByGesture && this.gesturePivotInViewport.HasValue)
				pivotInViewport = this.gesturePivotInViewport.Value;
			else
			{
				pivotInViewport = (this.latestPointerEventArgsOnImage is not null && !session.FitImageToViewport)
					? this.latestPointerEventArgsOnImage.GetCurrentPoint(this.imageScrollViewer).Position
					: new(viewportSize.Width / 2, viewportSize.Height / 2);
			}
			var pivot = new Vector(
				(pivotInViewport.X + viewportOffset.X) / contentSize.Width,
				(pivotInViewport.Y + viewportOffset.Y) / contentSize.Height);
			var anchor = new Vector(pivotInViewport.X / viewportSize.Width, pivotInViewport.Y / viewportSize.Height);
			this.targetImageViewportPivot = pivot;
			this.targetImageViewportPivotAnchor = anchor;
			this.Logger.LogTrace("Update viewport pivot, content: ({px:F3}, {py:F3}), anchor: ({ax:F3}, {ay:F3})", pivot.X, pivot.Y, anchor.X, anchor.Y);
		}
		// no active zoom — drop any stale pivot so non-zoom layout changes don't apply it
		else
		{
			this.targetImageViewportPivot = null;
			this.targetImageViewportPivotAnchor = null;
		}
	}


	/// <summary>
	/// Show menu of aligning to integer.
	/// </summary>
	public void ShowAlignToIntegerMenu(object? parameters)
	{
		if (parameters is not Control control)
			return;
		this.alignToIntegerMenu.PlacementTarget = control;
		this.alignToIntegerMenu.Open(control);
	}


	/// <summary>
	/// Show application info dialog.
	/// </summary>
	public void ShowApplicationInfoDialog() =>
		_ = this.Application.ShowApplicationInfoDialogAsync();


	/// <summary>
	/// Show application options dialog.
	/// </summary>
	public void ShowApplicationOptionsDialog() =>
		_ = this.Application.ShowApplicationOptionsDialogAsync();


	/// <summary>
	/// Show color space info.
	/// </summary>
	public void ShowColorSpaceInfo()
	{
		if (this.DataContext is not Session session || this.attachedWindow == null)
			return;
		var colorSpace = session.ColorSpace;
		_ = new ColorSpaceInfoDialog()
		{
			ColorSpace = colorSpace,
			IsReadOnly = !colorSpace.IsUserDefined,
		}.ShowDialog(this.attachedWindow);
	}


	/// <summary>
	/// Show color space management settings in application options.
	/// </summary>
	public void ShowColorSpaceManagementOptions() =>
		_ = this.Application.ShowApplicationOptionsDialogAsync(ApplicationOptionsDialog.ColorSpaceManagementSection);


	/// <summary>
	/// <see cref="ICommand"/> to show menu of image dimensions evaluation.
	/// </summary>
	public ICommand ShowEvaluateImageDimensionsMenuCommand { get; }


	/// <summary>
	/// Show file actions.
	/// </summary>
	public void ShowFileActions()
	{
		this.fileActionsMenu.PlacementTarget ??= this.fileActionsButton;
		this.fileActionsMenu.Open(this.fileActionsButton);
	}


	/// <summary>
	/// Show other actions.
	/// </summary>
	public void ShowOtherActions()
	{
		this.otherActionsMenu.PlacementTarget ??= this.otherActionsButton;
		this.otherActionsMenu.Open(this.otherActionsButton);
	}


	/// <summary>
	/// Show process info on UI or not.
	/// </summary>
	public bool ShowProcessInfo => this.GetValue(ShowProcessInfoProperty);


	/// <summary>
	/// Show screen color space info.
	/// </summary>
	public void ShowScreenColorSpaceInfo()
	{
		if (this.DataContext is not Session session 
			|| session.Owner is not Workspace workspace
			|| this.attachedWindow == null)
		{
			return;
		}
		var colorSpace = workspace.EffectiveScreenColorSpace;
		_ = new ColorSpaceInfoDialog()
		{
			ColorSpace = colorSpace,
			IsReadOnly = !colorSpace.IsUserDefined,
		}.ShowDialog(this.attachedWindow);
	}


	/// <summary>
	/// Check whether the ARGB color of selected rendered image pixel should be shown or not.
	/// </summary>
	public bool ShowSelectedRenderedImagePixelArgbColor => this.GetValue(ShowSelectedRenderedImagePixelArgbColorProperty);
	
	
	/// <summary>
	/// Check whether the L*a*b* color of selected rendered image pixel should be shown or not.
	/// </summary>
	public bool ShowSelectedRenderedImagePixelLabColor => this.GetValue(ShowSelectedRenderedImagePixelLabColorProperty);
	
	
	/// <summary>
	/// Check whether the XYZ color of selected rendered image pixel should be shown or not.
	/// </summary>
	public bool ShowSelectedRenderedImagePixelXyzColor => this.GetValue(ShowSelectedRenderedImagePixelXyzColorProperty);


	/// <summary>
	/// Show file in file explorer.
	/// </summary>
	public void ShowSourceFileInFileExplorer()
    {
		if (!Platform.IsOpeningFileManagerSupported)
			return;
		if (this.DataContext is not Session session)
			return;
		var fileName = session.SourceFileName;
		if (!string.IsNullOrEmpty(fileName))
			Platform.OpenFileManager(fileName);
	}


	// Start using small rendered image.
	void StartUsingSmallRenderedImage()
	{
		if (this.DataContext is not Session session)
			return;
		if (!session.FitImageToViewport && session.ImageDisplayScale > 0.999)
			return;
		this.stopUsingSmallRenderedImageAction.Cancel();
		if (!this.useSmallRenderedImage)
		{
			this.Logger.LogTrace("Start using small rendered image");
			this.useSmallRenderedImage = true;
			this.updateEffectiveRenderedImageAction.Schedule();
			this.updateEffectiveRenderedImageIntModeAction.Schedule();
		}
	}


	/// <summary>
	/// Status bar state.
	/// </summary>
	public StatusBarState StatusBarState => this.GetValue(StatusBarStateProperty);


	// Stop showing the image without filters by the key, which is kept being shown while the button is still being held.
	void StopShowingUnfilteredImageByKey(Session? session)
	{
		if (!this.isShowingUnfilteredImageByKey)
			return;
		this.isShowingUnfilteredImageByKey = false;
		if (session is not null)
			this.UpdateShowingUnfilteredImage(session);
	}


	// Get the nearest existing directory of the given one as start location of file picker.
	async Task<IStorageFolder?> TryGetStartLocationAsync(IStorageProvider storageProvider, string? directory)
	{
		try
		{
			// find nearest existing directory
			directory = await Task.Run(() =>
			{
				var candidate = directory;
				while (!string.IsNullOrEmpty(candidate) && !Directory.Exists(candidate))
					candidate = Path.GetDirectoryName(candidate);
				return candidate;
			}, CancellationToken.None);
			if (string.IsNullOrEmpty(directory))
				return null;

			// get folder
			return await storageProvider.TryGetFolderFromPathAsync(directory);
		}
		catch (Exception ex)
		{
			this.Logger.LogWarning(ex, "Unable to get start location of file picker, directory: {directory}", directory);
			return null;
		}
	}


	// Update state of panel at bottom of image viewer.
	void UpdateBottomPanelState()
	{
		this.bottomPanelGridRow.MinHeight = 0;
		this.bottomPanelGridRow.Height = new GridLength(0, GridUnitType.Pixel);
	}


	// Update whether the progress bar of image processing can be shown or not.
	void UpdateCanShowProgressBar()
	{
		if (this.DataContext is Session session && session.IsProcessingImage)
		{
			// delay showing so that short processing, such as rendering each frame when playing frames, doesn't make the progress bar flash. filtering
			// waits longer because dragging a slider of adjustment filters the image many times in a row
			if (!this.GetValue(CanShowProgressBarProperty))
				this.showProgressBarAction.Schedule(session.IsFilteringRenderedImage ? ShowProgressBarDelayForFiltering : ShowProgressBarDelay);
		}
		else
		{
			this.showProgressBarAction.Cancel();
			this.SetValue(CanShowProgressBarProperty, false);
		}
	}


	// Update whether the image without filters is shown or not, which is while the button or the key is being held.
	void UpdateShowingUnfilteredImage(Session session) =>
		session.ShowUnfilteredImage = this.isShowingUnfilteredImageByButton || this.isShowingUnfilteredImageByKey;


	// Update state of side panel.
	void UpdateSidePanelState(Session session)
	{
		if (session.IsFilterPanelVisible || session.IsRenderingParametersPanelVisible)
		{
			Grid.SetColumnSpan(this.imageViewerGrid, 2);
			Grid.SetColumnSpan(this.bottomPanelContainer, 1);
			this.sidePanelColumn.MinWidth = Session.MinRenderingParametersPanelSize;
			this.sidePanelColumn.Width = new GridLength(session.RenderingParametersPanelSize, GridUnitType.Pixel);
		}
		else
		{
			Grid.SetColumnSpan(this.imageViewerGrid, 4);
			Grid.SetColumnSpan(this.bottomPanelContainer, 3);
			this.sidePanelColumn.MinWidth = 0;
			this.sidePanelColumn.Width = new GridLength(0, GridUnitType.Pixel);
		}
	}


	/// <summary>
	/// Zoom image to 100%.
	/// </summary>
	public void ZoomToOriginalImageSize()
	{
		if (this.DataContext is not Session session)
			return;
		session.FitImageToViewport = false;
		session.ZoomToCommand.TryExecute(1.0);
	}
}
