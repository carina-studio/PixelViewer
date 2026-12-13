using Carina.PixelViewer.Media;
using System;
using System.Collections.Generic;

namespace Carina.PixelViewer.ViewModels
{
	/// <summary>
	/// Owner of one or more <see cref="Session"/> instances. Abstracts what a
	/// <see cref="Session"/> needs from its owner so that both <see cref="Workspace"/>
	/// and <see cref="ComparisonSession"/> can own sessions.
	/// </summary>
	interface ISessionOwner
	{
		/// <summary>Effective screen color space used for rendering owned sessions.</summary>
		ColorSpace EffectiveScreenColorSpace { get; }

		/// <summary>Observable of <see cref="EffectiveScreenColorSpace"/>.</summary>
		IObservable<ColorSpace> GetEffectiveScreenColorSpaceObservable();

		/// <summary>Sessions owned by this owner (used to pick a hibernation candidate).</summary>
		IEnumerable<Session> OwnedSessions { get; }
	}
}
