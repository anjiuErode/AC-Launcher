!define ACL_WINDOWS_FRAMEWORK "$%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
!define ACL_INSTALLER_SOURCE "${__FILEDIR__}\..\installer"
!tempfile ACL_UNINSTALL_UI_BINARY
!execute '"${ACL_WINDOWS_FRAMEWORK}\csc.exe" /nologo /warnaserror+ /optimize+ /target:winexe /platform:x64 /langversion:5 /codepage:65001 \
	/out:"${ACL_UNINSTALL_UI_BINARY}" \
	/win32manifest:"${ACL_INSTALLER_SOURCE}\AclInstaller.manifest" \
	/win32icon:"${ACL_INSTALLER_SOURCE}\..\icons\icon.ico" \
	/reference:"${ACL_WINDOWS_FRAMEWORK}\WPF\PresentationFramework.dll" \
	/reference:"${ACL_WINDOWS_FRAMEWORK}\WPF\PresentationCore.dll" \
	/reference:"${ACL_WINDOWS_FRAMEWORK}\WPF\WindowsBase.dll" \
	/reference:"${ACL_WINDOWS_FRAMEWORK}\System.Xaml.dll" \
	/resource:"${ACL_INSTALLER_SOURCE}\MainWindow.xaml",AclSetup.Window \
	/resource:"${ACL_INSTALLER_SOURCE}\..\icons\icon.png",AclSetup.Logo \
	"${ACL_INSTALLER_SOURCE}\InstallerChrome.cs" "${ACL_INSTALLER_SOURCE}\UninstallProgram.cs"' = 0

!define MUI_CUSTOMFUNCTION_UNGUIINIT un.ShowAclUninstallWindow

Function un.ShowAclUninstallWindow
	; Tauri's in-place _?= calls must keep the native path and exit codes.
	${If} $EXEDIR == $INSTDIR
		Return
	${EndIf}
	${GetOptions} $CMDLINE "/P" $0
	${IfNot} ${Errors}
		Return
	${EndIf}
	${GetOptions} $CMDLINE "/UPDATE" $0
	${IfNot} ${Errors}
		Return
	${EndIf}

	ClearErrors
	InitPluginsDir
	SetOutPath "$PLUGINSDIR"
	File /oname=AclUninstall.exe "${ACL_UNINSTALL_UI_BINARY}"
	${IfNot} ${Errors}
		HideWindow
		ExecWait '"$PLUGINSDIR\AclUninstall.exe" "$INSTDIR" "$EXEPATH"' $0
	${EndIf}
	${If} ${Errors}
		MessageBox MB_ICONEXCLAMATION|MB_OK "无法打开 ACL 卸载程序。请使用对应版本的安装包修复后重试。"
		StrCpy $0 2
	${EndIf}
	SetErrorLevel $0
	Quit
FunctionEnd

!delfile "${ACL_UNINSTALL_UI_BINARY}"
!undef ACL_UNINSTALL_UI_BINARY
!undef ACL_INSTALLER_SOURCE
!undef ACL_WINDOWS_FRAMEWORK

!macro NSIS_HOOK_PREUNINSTALL
	${GetOptions} $CMDLINE "/ACLUNINSTALLUI" $0
	${IfNot} ${Errors}
		${IfNot} ${Silent}
			SetErrorLevel 24
			Quit
		${EndIf}
		; The native silent workflow can force-close the launcher. The branded flow requires it closed first.
		!if "${INSTALLMODE}" == "currentUser"
			nsis_tauri_utils::FindProcessCurrentUser "${MAINBINARYNAME}.exe"
		!else
			nsis_tauri_utils::FindProcess "${MAINBINARYNAME}.exe"
		!endif
		Pop $0
		${If} $0 = 0
			SetErrorLevel 23
			Quit
		${EndIf}
	${EndIf}
	ClearErrors
!macroend
