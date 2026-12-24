# Contributing

Bug reports, tested hardware, translations and code are all welcome. Everything happens on [GitHub](https://github.com/MBcom/g-room).

## Report a changed Meet label

This is the most useful small contribution. If joining stops working because Google changed a button:

1. Find the new label, as described under [Update a pattern](meet-selectors.md#update-a-pattern).
2. Open an issue with the key (such as `join`), the new label, the language and the date.
3. Or change `meet-selectors.json` yourself and open a pull request. Add the new label and keep the old one.

## Report a bug

Include the G-Room version, the distribution, the browser version, what you expected and what happened, and the matching lines from the log.

**Remove secrets first.** Logs and configuration files can contain meeting codes, internal addresses, account names, tokens and passwords.

Do not report security problems in a public issue. Check the **Security** tab of the repository for a private way to report them. If there is none, open an issue that only asks for a contact, without details.

## Tell us about hardware

Cameras, microphones and mini-PCs that work are worth an issue too. Name the model, the firmware, the RTSP path or audio connection, and anything you had to change.

## Change the code

1. For anything larger than a small fix, open an issue first.
2. Fork the repository and create a branch.
3. Set up the project as described under [Development](development.md).
4. Keep the pull request to one topic, and describe how you tested it. For changes to the Meet automation, add a mock page or a test.
5. Write commit messages and documentation in English.

The project avoids dependencies on purpose. Please explain why one is needed before you add it.

## Improve the documentation

The website lives in `site/`. Every page has a link to its source at the end. The [README](../README.md) explains how to build it.

## License

G-Room is licensed under the [AGPL-3.0](../../LICENSE), and contributions are accepted under the same license. If you run a modified version that other people use over a network, the license requires you to offer them its source code.
