use std::io::{self, Write};

fn main() {
    let cli = sts2::Cli::parse();
    let mut stdout = Output {
        inner: io::stdout(),
        failure: None,
    };
    if sts2::cli_uses_streaming(&cli) {
        let exit_code = match sts2::run_cli_streaming(cli.clone(), &mut stdout) {
            Ok(code) => code,
            // The stream stopped because its output did, not because the command failed.
            Err(error)
                if stdout.failure.is_some()
                    && matches!(
                        error.payload["error"]["code"].as_str(),
                        Some("stdout_write_failed" | "output_write_failed")
                    ) =>
            {
                0
            }
            Err(error) => {
                let rendered = error.render(cli.json);
                stdout.finish(&rendered.stdout, rendered.exit_code);
            }
        };
        stdout.finish("", exit_code);
    }

    let response = match sts2::run_cli(cli.clone()) {
        Ok(response) => response,
        Err(error) => error.render(cli.json),
    };

    stdout.finish(&response.stdout, response.exit_code);
}

/// Stdout that remembers the first write error, however the command went on to report it.
struct Output {
    inner: io::Stdout,
    failure: Option<io::Error>,
}

impl Output {
    fn record<T>(&mut self, result: io::Result<T>) -> io::Result<T> {
        result.map_err(|error| {
            let kind = error.kind();
            if kind != io::ErrorKind::Interrupted {
                self.failure.get_or_insert(error);
            }
            kind.into()
        })
    }

    /// Writes the last of the output and exits. A reader that closed the pipe has what it
    /// wanted, so that keeps the command's exit code and says nothing.
    fn finish(&mut self, text: &str, exit_code: i32) -> ! {
        // A failure here is recorded and reported below.
        let _ = self.write_all(text.as_bytes()).and_then(|()| self.flush());
        let exit_code = match &self.failure {
            Some(error) if error.kind() != io::ErrorKind::BrokenPipe => {
                let _ = writeln!(
                    io::stderr(),
                    "error: failed to write command output: {error}"
                );
                if exit_code == 0 { 1 } else { exit_code }
            }
            _ => exit_code,
        };
        std::process::exit(exit_code);
    }
}

impl Write for Output {
    fn write(&mut self, buffer: &[u8]) -> io::Result<usize> {
        let result = self.inner.write(buffer);
        self.record(result)
    }

    fn flush(&mut self) -> io::Result<()> {
        let result = self.inner.flush();
        self.record(result)
    }
}
