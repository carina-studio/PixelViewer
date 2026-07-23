using ASControls = CarinaStudio.AppSuite.Controls;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Carina.PixelViewer.Media;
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
using Microsoft.Extensions.Logging;
using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Carina.PixelViewer.Controls;

/// <summary>
/// <see cref="Control"/>(View) of the rendering parameters of a <see cref="Session"/>.
/// </summary>
class RenderingParametersView : UserControl<IAppSuiteApplication>
{
	// Static fields.
	static readonly SettingKey<bool> IsColorParamsExpandedKey = new("SessionControl.IsColorParamsExpanded", true);
	static readonly SettingKey<bool> IsDimensionsParamsExpandedKey = new("SessionControl.IsDimensionsParamsExpanded", true);
	static readonly SettingKey<bool> IsFormatParamsExpandedKey = new("SessionControl.IsFormatParamsExpanded", true);
	static readonly SettingKey<bool> IsPlane1ParamsExpandedKey = new("SessionControl.IsPlane1ParamsExpanded", true);
	static readonly SettingKey<bool> IsPlane2ParamsExpandedKey = new("SessionControl.IsPlane2ParamsExpanded", true);
	static readonly SettingKey<bool> IsPlane3ParamsExpandedKey = new("SessionControl.IsPlane3ParamsExpanded", true);


	// Fields.
	readonly ContextMenu alignToIntegerMenu;
	Session? attachedSession;
	Avalonia.Controls.Window? attachedWindow;
	readonly ObservableCommandState<string> canSaveAsNewProfile = new();
	readonly ForwardedObservableBoolean canSaveOrSaveAsNewProfile;
	readonly ObservableCommandState<object?> canSaveProfile = new();
	readonly MutableObservableValue<bool> canShowEvaluateImageDimensionsMenu = new();
	readonly ComboBox colorSpaceComboBox;
	readonly ToggleButton evaluateImageDimensionsButton;
	readonly ContextMenu evaluateImageDimensionsMenu;
	readonly ComboBox imageRendererComboBox;
	readonly ComboBox yuvToBgraConverterComboBox;


	// Constructor.
	public RenderingParametersView()
	{
		// create command state observables
		this.canSaveOrSaveAsNewProfile = new(ForwardedObservableBoolean.CombinationMode.Or,
			false,
			this.canSaveAsNewProfile,
			this.canSaveProfile);

		// create commands
		this.SaveAsNewProfileCommand = new Command(this.SaveAsNewProfile, this.canSaveAsNewProfile);
		this.SaveOrSaveAsNewProfileCommand = new Command(this.SaveOrSaveAsNewProfile, this.canSaveOrSaveAsNewProfile);

		// load layout
		AvaloniaXamlLoader.Load(this);

		// setup controls
		void SetupSidePanelExpander(string name, SettingKey<bool> isExpandedKey)
		{
			this.Get<Expander>(name).Also(it =>
			{
				it.IsExpanded = this.PersistentState.GetValueOrDefault(isExpandedKey);
				it.GetObservable(Expander.IsExpandedProperty).Subscribe(isExpanded => this.PersistentState.SetValue(isExpandedKey, isExpanded), skipOnNextDuringSubscription: true);
			});
		}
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
		this.colorSpaceComboBox = this.Get<ComboBox>(nameof(colorSpaceComboBox));
		SetupSidePanelExpander("colorParamsExpander", IsColorParamsExpandedKey);
		SetupSidePanelExpander("dimensionsParamsExpander", IsDimensionsParamsExpandedKey);
		this.evaluateImageDimensionsButton = this.Get<ToggleButton>(nameof(this.evaluateImageDimensionsButton));
		this.evaluateImageDimensionsMenu = ((ContextMenu)this.Resources[nameof(evaluateImageDimensionsMenu)].AsNonNull()).Also(it =>
		{
			it.Closed += (_, _) => this.SynchronizationContext.Post(() => this.evaluateImageDimensionsButton.IsChecked = false);
			it.Opened += (_, _) => this.SynchronizationContext.Post(() => this.evaluateImageDimensionsButton.IsChecked = true);
		});
		SetupSidePanelExpander("formatParamsExpander", IsFormatParamsExpandedKey);
		this.imageRendererComboBox = this.Get<ComboBox>(nameof(imageRendererComboBox));
		SetupSidePanelExpander("plane1ParamsExpander", IsPlane1ParamsExpandedKey);
		SetupSidePanelExpander("plane2ParamsExpander", IsPlane2ParamsExpandedKey);
		SetupSidePanelExpander("plane3ParamsExpander", IsPlane3ParamsExpandedKey);
		this.yuvToBgraConverterComboBox = this.Get<ComboBox>(nameof(yuvToBgraConverterComboBox));

		// create commands which use the controls above
		this.ShowEvaluateImageDimensionsMenuCommand = new Command(() =>
		{
			if (this.evaluateImageDimensionsMenu.PlacementTarget is null)
			{
				this.evaluateImageDimensionsMenu.Bind(MinWidthProperty, new Binding { Path = $"{nameof(Bounds)}.{nameof(Size.Width)}", Source = this.evaluateImageDimensionsButton });
				this.evaluateImageDimensionsMenu.PlacementTarget = this.evaluateImageDimensionsButton;
			}
			this.evaluateImageDimensionsMenu.Open(this.evaluateImageDimensionsButton);
		}, this.canShowEvaluateImageDimensionsMenu);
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


	/// <inheritdoc/>
	protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
	{
		// call base
		base.OnAttachedToLogicalTree(e);

		// add event handlers
		this.Application.StringsUpdated += this.OnApplicationStringsUpdated;
		ColorSpace.CustomNameChanged += this.OnColorSpaceCustomNameChanged;

		// attach to window
		this.attachedWindow = this.FindLogicalAncestorOfType<Avalonia.Controls.Window>();
	}


	// Called when custom name of color space changed.
	void OnColorSpaceCustomNameChanged(object? sender, ColorSpaceEventArgs e) =>
		RefreshComboBoxContent(this.colorSpaceComboBox);


	/// <inheritdoc/>
	protected override void OnDataContextChanged(EventArgs e)
	{
		// call base
		base.OnDataContextChanged(e);

		// detach from session
		if (this.attachedSession is not null)
		{
			this.attachedSession.PropertyChanged -= this.OnSessionPropertyChanged;
			this.canSaveAsNewProfile.Unbind();
			this.canSaveProfile.Unbind();
			this.canShowEvaluateImageDimensionsMenu.Update(false);
		}

		// attach to session
		this.attachedSession = this.DataContext as Session;
		if (this.attachedSession is not null)
		{
			this.attachedSession.PropertyChanged += this.OnSessionPropertyChanged;
			this.canSaveAsNewProfile.Bind(this.attachedSession.SaveAsNewProfileCommand, "");
			this.canSaveProfile.Bind(this.attachedSession.SaveProfileCommand);
			this.canShowEvaluateImageDimensionsMenu.Update(this.attachedSession.IsSourceOpened);
		}
	}


	/// <inheritdoc/>
	protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
	{
		// remove event handlers
		this.Application.StringsUpdated -= this.OnApplicationStringsUpdated;
		ColorSpace.CustomNameChanged -= this.OnColorSpaceCustomNameChanged;

		// detach from window
		this.attachedWindow = null;

		// call base
		base.OnDetachedFromLogicalTree(e);
	}


	// Called when property of attached session changed.
	void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(Session.IsSourceOpened) && this.attachedSession is not null)
			this.canShowEvaluateImageDimensionsMenu.Update(this.attachedSession.IsSourceOpened);
	}


	// [Workaround] Force refreshing content shown by given combo box, including the content of its selection box.
	static void RefreshComboBoxContent(ComboBox comboBox)
	{
		var template = comboBox.ItemTemplate;
		comboBox.ItemTemplate = null;
		comboBox.ItemTemplate = template;
	}


	// Save as new profile.
	async Task SaveAsNewProfile()
	{
		// check state
		if (this.DataContext is not Session session)
		{
			this.Logger.LogError("No session to save as new profile");
			return;
		}

		// find window
		if (this.attachedWindow is null)
		{
			this.Logger.LogError("No window to show dialog");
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


	// Save parameters to current profile, or save them as new profile if current profile cannot be saved.
	async Task SaveOrSaveAsNewProfile()
	{
		// check state
		if (this.DataContext is not Session session)
		{
			this.Logger.LogError("No session to save profile");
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
	/// Show color space info.
	/// </summary>
	public void ShowColorSpaceInfo()
	{
		if (this.DataContext is not Session session || this.attachedWindow is null)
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
	public void ShowColorSpaceManagementOptions()
	{
		if (this.attachedWindow is not null)
			this.Application.ShowApplicationOptionsDialogAsync(this.attachedWindow, nameof(ApplicationOptionsDialogSection.ColorSpaceManagement));
	}


	/// <summary>
	/// <see cref="ICommand"/> to show menu of image dimensions evaluation.
	/// </summary>
	public ICommand ShowEvaluateImageDimensionsMenuCommand { get; }
}
