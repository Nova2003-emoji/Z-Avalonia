//! Cross-platform process metrics (RSS / thread count) used by `host.metrics`.

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct ProcessStat {
    pub rss_mb: Option<u64>,
    /// Private (non-shared) resident memory. Windows: `PrivateUsage`; Linux: `Private_Dirty`.
    pub private_mb: Option<u64>,
    pub threads: Option<u64>,
}

#[cfg(target_os = "linux")]
pub fn read_process(pid: Option<u32>) -> ProcessStat {
    let Some(pid) = pid else {
        return ProcessStat::default();
    };
    let status = match std::fs::read_to_string(format!("/proc/{pid}/status")) {
        Ok(status) => status,
        Err(_) => return ProcessStat::default(),
    };
    let mut stat = ProcessStat::default();
    for line in status.lines() {
        if let Some(value) = line.strip_prefix("VmRSS:") {
            stat.rss_mb = value
                .split_whitespace()
                .next()
                .and_then(|kb| kb.parse::<u64>().ok())
                .map(|kb| kb / 1024);
        } else if let Some(value) = line.strip_prefix("Threads:") {
            stat.threads = value.trim().parse().ok();
        }
    }
    // `Private_Dirty` (the process's own anonymous dirty pages) only lives in smaps_rollup on
    // modern kernels; it is a best-effort supplement to VmRSS, never a hard requirement.
    if let Ok(rollup) = std::fs::read_to_string(format!("/proc/{pid}/smaps_rollup")) {
        stat.private_mb = rollup
            .lines()
            .find_map(|line| line.strip_prefix("Private_Dirty:"))
            .and_then(|value| value.split_whitespace().next())
            .and_then(|kb| kb.parse::<u64>().ok())
            .map(|kb| kb / 1024);
    }
    stat
}

#[cfg(target_os = "windows")]
pub fn read_process(pid: Option<u32>) -> ProcessStat {
    use windows_sys::Win32::Foundation::CloseHandle;
    use windows_sys::Win32::System::ProcessStatus::{
        GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS_EX,
    };
    use windows_sys::Win32::System::Threading::{
        GetCurrentProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
    };

    let (handle, owned) = match pid {
        Some(pid) => unsafe { (OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid), true) },
        None => unsafe { (GetCurrentProcess(), false) },
    };
    if handle.is_null() {
        return ProcessStat::default();
    }
    let mut counters = PROCESS_MEMORY_COUNTERS_EX::default();
    counters.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32;
    let ok = unsafe {
        GetProcessMemoryInfo(
            handle,
            std::ptr::addr_of_mut!(counters).cast(),
            std::mem::size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32,
        )
    };
    if owned {
        unsafe {
            CloseHandle(handle);
        }
    }
    if ok == 0 {
        return ProcessStat::default();
    }
    ProcessStat {
        rss_mb: Some((counters.WorkingSetSize as u64) / (1024 * 1024)),
        private_mb: Some((counters.PrivateUsage as u64) / (1024 * 1024)),
        threads: None,
    }
}

#[cfg(not(any(target_os = "linux", target_os = "windows")))]
pub fn read_process(_pid: Option<u32>) -> ProcessStat {
    ProcessStat::default()
}

pub fn read_self() -> ProcessStat {
    read_process(Some(std::process::id()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn current_process_has_a_working_set() {
        let stat = read_self();
        if cfg!(any(target_os = "linux", target_os = "windows")) {
            assert!(stat.rss_mb.unwrap_or(0) > 0);
        }
    }

    #[test]
    fn private_memory_never_exceeds_the_working_set() {
        let stat = read_self();
        if let (Some(rss), Some(private)) = (stat.rss_mb, stat.private_mb) {
            assert!(private > 0, "private memory should be reported on this platform");
            assert!(
                private <= rss + 64,
                "private {private} MB should be close to RSS {rss} MB"
            );
        }
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn missing_pid_returns_empty_stat() {
        assert_eq!(read_process(Some(u32::MAX)), ProcessStat::default());
        assert_eq!(read_process(None), ProcessStat::default());
    }
}
