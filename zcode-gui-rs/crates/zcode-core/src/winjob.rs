//! Windows Job Object for the agent process tree.
//!
//! `kill_on_drop` only reaps the direct agent child; tools/MCP servers spawned by the agent
//! would survive a GUI crash. The job is created with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` and
//! assigned before the agent does any work, so closing the handle (normal exit or crash) kills
//! the whole tree. Nested jobs are supported on Windows 8+; if assignment fails we log and
//! continue without the job instead of blocking startup.
#![cfg(target_os = "windows")]

use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
use windows_sys::Win32::System::JobObjects::{
    AssignProcessToJobObject, CreateJobObjectW, JobObjectExtendedLimitInformation,
    SetInformationJobObject, JOBOBJECT_EXTENDED_LIMIT_INFORMATION,
    JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
};

pub struct JobHandle {
    handle: HANDLE,
}

// HANDLE is a process-local kernel handle; moving the guard between threads is fine.
unsafe impl Send for JobHandle {}
unsafe impl Sync for JobHandle {}

impl JobHandle {
    /// Create a kill-on-close job and assign the spawned agent process to it.
    pub fn assign(child: &tokio::process::Child) -> Result<Self, String> {
        unsafe {
            let job = CreateJobObjectW(std::ptr::null(), std::ptr::null());
            if job.is_null() {
                return Err(format!(
                    "CreateJobObjectW failed: {}",
                    std::io::Error::last_os_error()
                ));
            }
            let mut info: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            let ok = SetInformationJobObject(
                job,
                JobObjectExtendedLimitInformation,
                &info as *const _ as *const core::ffi::c_void,
                std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
            );
            if ok == 0 {
                let err = std::io::Error::last_os_error();
                CloseHandle(job);
                return Err(format!("SetInformationJobObject failed: {err}"));
            }
            let process = child
                .raw_handle()
                .ok_or_else(|| "agent process handle unavailable".to_string())?
                as HANDLE;
            if AssignProcessToJobObject(job, process) == 0 {
                let err = std::io::Error::last_os_error();
                CloseHandle(job);
                return Err(format!("AssignProcessToJobObject failed: {err}"));
            }
            Ok(Self { handle: job })
        }
    }
}

impl Drop for JobHandle {
    fn drop(&mut self) {
        unsafe {
            // KILL_ON_JOB_CLOSE: closing the last handle terminates every process in the job.
            let _ = CloseHandle(self.handle);
        }
    }
}
