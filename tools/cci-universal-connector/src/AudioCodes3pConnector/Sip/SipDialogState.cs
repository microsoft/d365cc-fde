namespace AudioCodes3pConnector.Sip;

/// <summary>
/// Captures the SIP dialog state needed to send in-dialog requests (BYE, REFER)
/// from our side after the call is established.
/// The TCP stream is tracked separately in <see cref="SipServer._dialogStreams"/>
/// keyed by <see cref="CallId"/>.
/// </summary>
internal sealed record SipDialogState(
    /// <summary>SIP Call-ID of the dialog.</summary>
    string CallId,

    /// <summary>Our To-tag — added by us in the 200 OK.</summary>
    string LocalTag,

    /// <summary>Remote From-tag — from the SBC's INVITE.</summary>
    string RemoteTag,

    /// <summary>Remote Contact URI — where to send BYE / REFER (SBC's Contact in the INVITE).</summary>
    string RemoteContactUri,

    /// <summary>Our SIP address (was the To URI in the INVITE).</summary>
    string LocalAddress,

    /// <summary>Remote SIP address (was the From URI in the INVITE, without tag).</summary>
    string RemoteAddress
);
