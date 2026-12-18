// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

using Crestron.DeviceDrivers.EntityModel.Data;
using Crestron.DeviceDrivers.SDK.EntityModel.Attributes;
using LgWebOs.Client;
using System.Runtime.Serialization;

namespace LgWebOsCrestronDriver;

[DataContract]
internal sealed class HdmiInventory
	{
	[DataMember (Name = "target")] internal string? Target { get; set; }
	[DataMember (Name = "inputs")] internal TvInput[]? Inputs { get; set; }
	}

[EntityDataType (Id = "devicePower:State")]
public enum DevicePowerState { Off, PoweringOn, On, PoweringOff }

[EntityDataType (Id = "crestron:CommandFunction")]
public enum CommandFunction { Pulse, High, Low }

[EntityDataType (Id = "mediaContentContext:Suitability")]
public enum ContentSuitability { Secondary, Primary }

[EntityDataType (Id = "mediaDevice:ContentAttribute")]
public enum ContentAttribute { Video, Audio, StereoAudio, MultichannelAudio }

[EntityDataType (Id = "mediaDevice:ConnectorType")]
public enum ConnectorType { Hdmi, Generic, Arc, OpticalAudio }

[EntityDataType (Id = "mediaDevice:Node")]
public sealed class MediaNode (string name, ICollection<ContentAttribute> contentAttributes, string? entity = null)
	{
	[EntityProperty] public string Name { get; } = name;
	[EntityProperty (Type = DriverEntityValueType.Entity)] public string? Entity { get; } = entity;
	[EntityProperty] public ICollection<ContentAttribute> ContentAttributes { get; } = contentAttributes;
	[EntityProperty] public bool ExternallyRoutedOnly => false;
	}

[EntityDataType (Id = "mediaDevice:Connector")]
public sealed class MediaConnector (string name, string node, ConnectorType type, ICollection<ContentAttribute> contentAttributes, string? group = null)
	{
	[EntityProperty] public string Name { get; } = name;
	[EntityProperty] public string Node { get; } = node;
	[EntityProperty] public ConnectorType Type { get; } = type;
	[EntityProperty] public string? Group { get; } = group;
	[EntityProperty] public ICollection<ContentAttribute> ContentAttributes { get; } = contentAttributes;
	}

[EntityDataType (Id = "mediaDevice:AvailableRoute")]
public sealed class AvailableRoute (ICollection<string> audioSources, ICollection<string> videoSources, bool permanentlyActive)
	{
	[EntityProperty] public ICollection<string> AudioSources { get; } = audioSources;
	[EntityProperty] public ICollection<string> VideoSources { get; } = videoSources;
	[EntityProperty] public bool PermanentlyActive { get; } = permanentlyActive;
	}

[EntityDataType (Id = "mediaDevice:ActiveRoute")]
[DataContract]
public sealed class ActiveRoute (string? audio, string? video)
	{
	[EntityProperty, DataMember (Name = "audio")] public string? Audio { get; private set; } = audio;
	[EntityProperty, DataMember (Name = "video")] public string? Video { get; private set; } = video;
	}
