// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

using LgCrestronDisplay.Common;

namespace LgWebOsCrestronDriver;

internal static class WebOsMediaGraph
	{
	internal static DisplayMediaGraph Create (DisplayInput[] inputs, string? arcInput = null, bool optical = false) =>
		Prepare (new DisplayMediaGraph (inputs, arcInput, optical));

	internal static DisplayMediaGraph WithAudioOutputs (DisplayMediaGraph current, string? arcInput, bool optical)
		{
		DisplayMediaGraph next = current.WithAudioOutputs (arcInput, optical);
		return ReferenceEquals (current, next) ? current : Prepare (next);
		}

	// Home connects the room directly to the display node. A generic connector
	// on that same node also advertises a separate, unwired AV output.
	// Only edit newly constructed graphs, before publication or notification.
	private static DisplayMediaGraph Prepare (DisplayMediaGraph graph)
		{
		_ = graph.Connectors.Remove ("built-in-display");
		return graph;
		}
	}