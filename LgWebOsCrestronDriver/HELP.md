# Install and verify LG webOS V2

1. Import the `.pkg` and update the existing native LG webOS display in Crestron Home. Keep the existing pairing and connections. For a new installation, configure the TV address and accept the pairing prompt on the TV.
2. Configure the HDMI sources and display paths in Home. For eARC, configure the TV’s ARC/eARC input and enter the optional LG soundbar address if the room should send volume and mute directly to it.
3. If native routing stops working after a live reload, turn on **Enable Room Command Workaround** in the display’s configuration. Enter the Home room and display IDs as `room-id/display-id`. Supply the processor SSH username, masked password and verified SHA-256 host-key fingerprint. A blank SSH host selects the processor’s primary IPv4 address.
4. If the room reports off while the TV stays on, add **Standby for Room** to that room’s **Media Zone Off** event. Verify the event after importing programming or replacing the display entry. This action uses the same workaround setting.
5. With the TV in standby, select a source through Home and verify that the TV wakes on the input configured for that source. Select a second available source and check its input. Press Room Power and verify the LG enters standby. Run these checks after the driver update without a processor restart when diagnosing live reload behavior.

Use SSH credentials for the processor that runs this driver. Keep the processor password and TV pairing material out of public logs and release artifacts.

## Recovering after a TV address change

With secure webOS on port 3001, the driver uses the configured TV MAC to look for a new IPv4 address after repeated connection failures. It looks on the directly attached subnet and actively checks the last known /24 on larger networks. The TV must be reachable on that network. The existing Wake-on-LAN sequence runs when Home requests power or a route.

The driver verifies the saved webOS certificate before sending the existing pairing key to a new address. After successful registration with the same key, it remembers the verified address in the existing pairing record and tries it first on reconnect. Keep the configured TV address unchanged when relying on automatic recovery so the driver can find the original pairing record. Port 3000 continues to use the configured address.
